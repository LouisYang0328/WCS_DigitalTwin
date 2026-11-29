/* P4/P5 端到端：照片标定作业 → 保存标定；AI 提案 → 人工批准 → 新版本。
 *
 * 前置：网关（Workbench + MySQL + Worker 令牌）已启动。
 * 用法：MODEL_WORKER_TOKEN=... node tools/modeling/run-photo-ai-poc.cjs
 *
 * 照片用 1×1 PNG 占位（求解只用像素坐标，不读图像内容）；控制点由已知相机生成，
 * 因此这里验证的是"链路与口径"，不是现场精度。
 */
'use strict';

const { spawnSync } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');

const root = path.resolve(__dirname, '..', '..');
const BASE = (process.env.WCS_GATEWAY_URL || 'http://127.0.0.1:5080').replace(/\/$/, '');
const PROJECT = process.env.WCS_PROJECT || 'default';
const TOKEN = process.env.MODEL_WORKER_TOKEN || '';
const SCENE = 'p45-scene';
const PNG = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==',
  'base64');
let cookie = '';

function check(condition, message, payload) {
  if (condition) return;
  console.error('✗ ' + message);
  if (payload !== undefined) console.error(JSON.stringify(payload, null, 2));
  process.exit(1);
}

async function api(method, url, body) {
  const response = await fetch(BASE + url, {
    method,
    headers: {
      ...(cookie ? { cookie } : {}),
      ...(body && !(body instanceof FormData) ? { 'content-type': 'application/json' } : {})
    },
    body: body instanceof FormData ? body : body === undefined ? undefined : JSON.stringify(body)
  });
  const text = await response.text();
  let payload = null;
  try { payload = text ? JSON.parse(text) : null; } catch { payload = text; }
  return { status: response.status, payload };
}

async function login() {
  const response = await fetch(`${BASE}/api/auth/login`, {
    method: 'POST', headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ username: 'sa', password: '0000' })
  });
  check(response.ok, '登录失败');
  const cookies = typeof response.headers.getSetCookie === 'function'
    ? response.headers.getSetCookie() : [response.headers.get('set-cookie')].filter(Boolean);
  cookie = cookies.map(item => item.split(';')[0]).join('; ');
}

function runWorker() {
  const python = process.env.PYTHON || (process.platform === 'win32' ? 'python' : 'python3');
  const result = spawnSync(python, ['worker.py', '--once'], {
    cwd: path.join(root, 'services/model-service'),
    env: { ...process.env, WCS_GATEWAY_URL: BASE, MODEL_WORKER_TOKEN: TOKEN, MODEL_WORKER_NAME: 'photo-ai-poc' },
    encoding: 'utf8'
  });
  check(result.status === 0, `Worker 失败：${result.stderr}`);
  if (result.stdout.includes('没有待处理作业')) throw new Error('队列为空，作业未被领取');
}

async function waitJob(jobId) {
  for (let attempt = 0; attempt < 20; attempt += 1) {
    const current = (await api('GET', `/api/projects/${PROJECT}/modeling/jobs/${jobId}`)).payload;
    if (['succeeded', 'failed', 'waiting_input', 'cancelled'].includes(current.status)) return current;
    await new Promise(resolve => setTimeout(resolve, 300));
  }
  throw new Error('作业超时');
}

// 相机位于世界 +Z 轴，朝向 -Z。绕 X 轴转 180° 将世界向上的 Y 转为图像向下。
const CAMERA = { fx: 1200, fy: 1200, cx: 960, cy: 540, tz: 30 };
function project(point) {
  const depth = CAMERA.tz - point[2];
  return [CAMERA.fx * point[0] / depth + CAMERA.cx, -CAMERA.fy * point[1] / depth + CAMERA.cy];
}
let seed = 20261115;
function random() { seed = (seed * 1103515245 + 12345) % 2147483648; return seed / 2147483648; }
function sample(count) {
  const points = [];
  while (points.length < count) {
    const point = [(random() - 0.5) * 12, random() * 5, (random() - 0.5) * 12];
    if (CAMERA.tz - point[2] > 5) points.push(point);
  }
  return points;
}

async function ensureSceneVersion() {
  // 直接导入一份最小场景文档（也验证 import 的 body 路径），含一个 0.7° 歪斜的输送段。
  // 版本号每次运行唯一：不可变版本不允许覆盖，重复跑只能产生新版本。
  const version = 'p45-base-' + Date.now().toString(36);
  const document = {
    schemaVersion: 1,
    projectCode: PROJECT,
    sceneId: SCENE,
    version,
    status: 'draft',
    coordinates: { unit: 'm', up: 'Y', handedness: 'right', cadUnit: 'mm', cadScale: 0.001, cadFlipY: true },
    floors: [{ level: 1, name: '一层', elevation: 0 }],
    objects: [
      {
        id: 'default:1:conveyor:1028', kind: 'conveyor', floor: '1',
        templateId: 'conveyor', templateVersion: '1.0.0',
        position: { x: 1.8, y: 0, z: -2.3 }, yawDeg: 0.7,
        size: { width: 1.6, length: 0.6, height: 0.64 },
        params: { segment: 'branch', surfaceHeight: 0.56 },
        source: { drawingNo: '1028' }, assumed: ['height']
      },
      {
        id: 'default:*:crane:TC01', kind: 'crane', floor: '*',
        templateId: 'crane', templateVersion: '1.0.0',
        position: { x: 0, y: 0, z: 0 }, yawDeg: 0,
        size: { width: 1.8, length: 40, height: 20 },
        params: { aisle: 0, spansFloors: [1] },
        source: { drawingNo: 'TC01' }, assumed: []
      }
    ]
  };
  const imported = await api('POST', `/api/projects/${PROJECT}/modeling/import`, {
    sceneDocument: document, sceneId: SCENE, version
  });
  check(imported.status === 201, '导入基础版本失败', imported.payload);
  return imported.payload.info.version;
}

async function main() {
  if (!TOKEN) { console.error('请设置 MODEL_WORKER_TOKEN'); process.exit(2); }
  await login();
  const baseVersion = await ensureSceneVersion();
  console.log(`✓ 基础版本 ${baseVersion}`);

  // ---------- P4：照片标定 ----------
  const form = new FormData();
  form.append('kind', 'photo');
  form.append('file', new Blob([PNG], { type: 'image/png' }), 'poc-photo.png');
  const photo = (await api('POST', `/api/projects/${PROJECT}/modeling/assets`, form)).payload;
  check(photo && photo.id, '照片上传失败', photo);

  const solveWorld = sample(10);
  const validateWorld = sample(10);
  const payload = {
    photoAssetId: photo.id,
    sceneId: SCENE,
    sceneVersion: baseVersion,
    image: { width: 1920, height: 1080 },
    solvePoints: solveWorld.map(point => ({ pixel: project(point), world: point })),
    validatePoints: validateWorld.map(point => ({ pixel: project(point), world: point }))
  };
  const job = (await api('POST', `/api/projects/${PROJECT}/modeling/jobs`, {
    assetId: photo.id, kind: 'photo.calibrate', input: payload
  })).payload;
  runWorker();
  const finished = await waitJob(job.id);
  check(finished.status === 'succeeded', `标定作业失败：${finished.status}`, finished.error);
  const calibration = (await api('GET', `/api/projects/${PROJECT}/modeling/jobs/${job.id}/output`)).payload.calibration;
  check(calibration.status === 'pass', '合成数据标定应通过', calibration.validate);
  check(calibration.evidenceLevel === 'E2', `10 个验证点应达 E2，实际 ${calibration.evidenceLevel}`);
  console.log(`✓ 标定通过：${calibration.validate.medianPx}px / ${calibration.validate.worldMedianMm}mm (${calibration.evidenceLevel})`);

  const saved = await api('POST', `/api/projects/${PROJECT}/modeling/photo-calibrations`, {
    jobId: job.id, sceneId: SCENE, sceneVersion: baseVersion
  });
  check(saved.status === 201, '保存标定失败', saved.payload);
  const listed = (await api('GET', `/api/projects/${PROJECT}/modeling/photo-calibrations?sceneId=${SCENE}`)).payload;
  check(listed.length >= 1, '标定列表为空');

  // ---------- P5：AI 提案 ----------
  const versionsBefore = (await api('GET', `/api/projects/${PROJECT}/modeling/scenes?sceneId=${SCENE}`)).payload;
  const generated = await api('POST', `/api/projects/${PROJECT}/modeling/ai/proposals`, {
    sceneId: SCENE, baseVersion, hint: '检查朝向'
  });
  check(generated.status === 201, '生成提案失败', generated.payload);
  const proposal = generated.payload.proposal;
  check(proposal.status === 'pending', '提案应处于待审批');
  const changes = proposal.changes || [];
  check(changes.length === 1 && changes[0].field === 'yawDeg', '启发式应只提出朝向吸附', changes);
  console.log(`✓ 提案 ${proposal.id.slice(0, 8)}：${proposal.provider} 建议 yawDeg ${changes[0].before} → ${changes[0].after}`);

  // 未批准前不得产生新版本
  const versionsAfter = (await api('GET', `/api/projects/${PROJECT}/modeling/scenes?sceneId=${SCENE}`)).payload;
  check(versionsAfter.length === versionsBefore.length, '提案不应自动生成版本',
    { before: versionsBefore.length, after: versionsAfter.length });

  const approved = await api('POST',
    `/api/projects/${PROJECT}/modeling/ai/proposals/${proposal.id}/approve?sceneId=${SCENE}`);
  check(approved.status === 201, '批准提案失败', approved.payload);
  const resultVersion = approved.payload.info.version;
  const document = (await api('GET',
    `/api/projects/${PROJECT}/modeling/scenes/${resultVersion}?sceneId=${SCENE}`)).payload.sceneDocument;
  const conveyor = document.objects.find(item => item.kind === 'conveyor');
  check(Math.abs(conveyor.yawDeg) < 1e-6, `批准后朝向应吸附为 0，实际 ${conveyor.yawDeg}`);

  // 幂等与重复批准：已处理提案不能被再次批准
  const again = await api('POST', `/api/projects/${PROJECT}/modeling/ai/proposals/${proposal.id}/approve?sceneId=${SCENE}`);
  check(again.status === 409, '重复批准应被拒绝', again.payload);
  console.log(`✓ 提案批准 → ${resultVersion}，yawDeg=${conveyor.yawDeg}，重复批准被拒绝`);

  console.log('PASS: 照片标定（作业→落库）与 AI 提案（生成→审批→新版本）全链路通过。');
}

main().catch(error => {
  console.error('FAIL:', error.message);
  process.exit(1);
});
