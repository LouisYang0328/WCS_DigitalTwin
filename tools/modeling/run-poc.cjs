/* P1-06 端到端 PoC：登录 → 上传 DXF → 建作业 → 跑 Worker → 取回场景 → 装配验证。
 *
 * 用法（需要已启动网关、MySQL 与 Python 3）：
 *   node tools/modeling/run-poc.cjs
 * 环境变量：
 *   WCS_GATEWAY_URL      默认 http://127.0.0.1:5080
 *   WCS_USER / WCS_PASS  默认 sa / 0000
 *   WCS_PROJECT          默认 default
 *   MODEL_WORKER_TOKEN   必须与网关 Modeling:WorkerToken 一致
 *
 * 这是"最小作业链"的证据脚本，不是产品入口：它故意不隐藏任何中间结果，
 * 失败时把作业 error 与校验报告原样打印出来。
 */
'use strict';

const { spawnSync } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');

const root = path.resolve(__dirname, '..', '..');
const BASE = (process.env.WCS_GATEWAY_URL || 'http://127.0.0.1:5080').replace(/\/$/, '');
const PROJECT = process.env.WCS_PROJECT || 'default';
const USER = process.env.WCS_USER || 'sa';
const PASS = process.env.WCS_PASS || '0000';
const TOKEN = process.env.MODEL_WORKER_TOKEN || '';
const FIXTURE = path.join(root, 'tests/fixtures/modeling/poc-rack-area.dxf');

if (!TOKEN) {
  console.error('请设置 MODEL_WORKER_TOKEN（与网关 Modeling:WorkerToken 一致）。');
  process.exit(2);
}
if (!fs.existsSync(FIXTURE)) {
  console.error(`缺少夹具 ${FIXTURE}`);
  process.exit(2);
}

let cookie = '';

async function api(method, url, body, headers = {}) {
  const response = await fetch(BASE + url, {
    method,
    headers: { ...(cookie ? { cookie } : {}), ...headers },
    body
  });
  const text = await response.text();
  let payload = null;
  try { payload = text ? JSON.parse(text) : null; } catch { payload = text; }
  if (!response.ok) {
    const error = new Error(`${method} ${url} → HTTP ${response.status}: ${typeof payload === 'string' ? payload : JSON.stringify(payload)}`);
    error.payload = payload;
    throw error;
  }
  return payload;
}

async function login() {
  const response = await fetch(`${BASE}/api/auth/login`, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ username: USER, password: PASS })
  });
  if (!response.ok) throw new Error(`登录失败: HTTP ${response.status}`);
  const cookies = typeof response.headers.getSetCookie === 'function'
    ? response.headers.getSetCookie() : [response.headers.get('set-cookie')].filter(Boolean);
  cookie = cookies.map(item => item.split(';')[0]).join('; ');
  const session = await response.json();
  console.log(`登录 ${session.user.username}（${session.user.role}）`);
}

async function uploadAsset() {
  const form = new FormData();
  form.append('kind', 'dxf');
  const buffer = fs.readFileSync(FIXTURE);
  form.append('file', new Blob([buffer], { type: 'application/dxf' }), path.basename(FIXTURE));
  const asset = await api('POST', `/api/projects/${PROJECT}/modeling/assets`, form);
  console.log(`上传资产 ${asset.displayName}（${asset.sizeBytes} 字节, sha256 ${asset.sha256.slice(0, 12)}…）`);
  return asset;
}

async function createJob(asset) {
  const job = await api('POST', `/api/projects/${PROJECT}/modeling/jobs`, JSON.stringify({
    assetId: asset.id,
    kind: 'dxf.parse',
    input: { sceneId: 'poc-rack-area', floors: [{ level: 1, name: '一层', elevation: 0 }] }
  }), { 'content-type': 'application/json' });
  console.log(`创建作业 ${job.id}（${job.status}）`);
  return job;
}

function runWorker() {
  const python = process.env.PYTHON || (process.platform === 'win32' ? 'python' : 'python3');
  const result = spawnSync(python, ['worker.py', '--once'], {
    cwd: path.join(root, 'services/model-service'),
    env: { ...process.env, WCS_GATEWAY_URL: BASE, MODEL_WORKER_TOKEN: TOKEN, MODEL_WORKER_NAME: 'poc-worker' },
    encoding: 'utf8'
  });
  process.stdout.write(result.stdout || '');
  if (result.stderr) process.stderr.write(result.stderr);
  if (result.status !== 0) throw new Error(`Worker 退出码 ${result.status}`);
}

async function waitForJob(jobId, timeoutMs = 30000) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const job = await api('GET', `/api/projects/${PROJECT}/modeling/jobs/${jobId}`);
    if (['succeeded', 'failed', 'cancelled'].includes(job.status)) return job;
    await new Promise(resolve => setTimeout(resolve, 300));
  }
  throw new Error('作业超时未结束');
}

async function main() {
  await login();
  const health = await api('GET', '/api/health');
  console.log(`网关 ${health.status} / 数据库 ${health.database}`);

  const asset = await uploadAsset();
  const job = await createJob(asset);
  // 队列可能还有历史作业：反复启动 Worker 直到本次作业结束，避免 PoC 受队列顺序影响。
  let finished = null;
  for (let round = 0; round < 10 && !finished; round += 1) {
    runWorker();
    const current = await api('GET', `/api/projects/${PROJECT}/modeling/jobs/${job.id}`);
    if (['succeeded', 'failed', 'cancelled'].includes(current.status)) finished = current;
  }
  finished = finished || await waitForJob(job.id);
  console.log(`作业结束：${finished.status}（attempt ${finished.attempt}）`);
  if (finished.status !== 'succeeded') {
    console.error('作业未成功，error =', JSON.stringify(finished.error, null, 2));
    process.exit(1);
  }

  const scene = await api('GET', finished.sceneUrl);
  const byKind = scene.objects.reduce((acc, item) => ({ ...acc, [item.kind]: (acc[item.kind] || 0) + 1 }), {});
  console.log(`场景文档 ${scene.sceneId}@${scene.version}：${scene.objects.length} 个对象 ${JSON.stringify(byKind)}`);
  console.log('警告：');
  for (const warning of scene.warnings || []) console.log('  - ' + warning);

  // 用真实 three.js 装配一次：证明"图纸 → 服务端校验 → SceneDocument → 三维"整链可用。
  const THREE = require(path.join(root, 'assets/three.min.js'));
  const vm = require('node:vm');
  const context = { THREE, console };
  context.window = context;
  vm.createContext(context);
  for (const file of ['rack-model.js', 'conveyor-model.js', 'crane-model.js']) {
    vm.runInContext(fs.readFileSync(path.join(root, 'assets/js/equipment', file), 'utf8'), context, { filename: file });
  }
  const factories = require(path.join(root, 'assets/js/scene/equipment-factories.js'))
    .create({ THREE, globals: context });
  const loader = require(path.join(root, 'assets/js/scene/scene-document-loader.js'))
    .create({ THREE, factories });
  const session = loader.load(scene);
  console.log(`装配结果：${session.summary.objects} 个对象，占位 ${session.summary.placeholders}，` +
    `引擎 ${factories.engineOk ? '匹配' : '不匹配'}`);
  if (session.summary.placeholders > 0) {
    console.error('存在占位对象：' + session.summary.warnings.join(' | '));
    session.dispose();
    process.exit(1);
  }
  const selected = session.select(scene.objects[0].id);
  if (!selected) throw new Error('选中失败：' + scene.objects[0].id);
  console.log(`选中 ${selected.id}（${selected.templateId}@${selected.templateVersion}）`);
  session.dispose();
  console.log('PASS: DXF → 作业 → 校验 → SceneDocument → 三维装配 全链路通过。');
}

main().catch(error => {
  console.error('FAIL:', error.message);
  process.exit(1);
});
