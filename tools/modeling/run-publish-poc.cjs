/* P2-09 端到端：作业 → 导入草稿 → 变更集 → 发布 → Runtime 读取 → 幂等与并发拒绝。
 *
 * 前置：网关（Workbench + MySQL + Worker 令牌）已启动，且已跑过 run-poc 产生成功作业；
 * 本脚本自己会创建作业并驱动 Worker，因此可独立运行。
 *
 * 用法：
 *   MODEL_WORKER_TOKEN=... node tools/modeling/run-publish-poc.cjs
 *
 * 断言失败即退出码 1，并打印服务端返回的校验报告原文，便于定位是哪一步不合规。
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

let cookie = '';

async function api(method, url, body, headers = {}) {
  const response = await fetch(BASE + url, {
    method,
    headers: {
      ...(cookie ? { cookie } : {}),
      ...(body && !(body instanceof FormData) ? { 'content-type': 'application/json' } : {}),
      ...headers
    },
    body: body instanceof FormData ? body : body === undefined ? undefined : JSON.stringify(body)
  });
  const text = await response.text();
  let payload = null;
  try { payload = text ? JSON.parse(text) : null; } catch { payload = text; }
  return { status: response.status, payload };
}

async function must(method, url, body, label) {
  const result = await api(method, url, body);
  if (result.status >= 400) {
    console.error(`✗ ${label || url} → HTTP ${result.status}`);
    console.error(JSON.stringify(result.payload, null, 2));
    process.exit(1);
  }
  return result.payload;
}

async function login() {
  const response = await fetch(`${BASE}/api/auth/login`, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ username: USER, password: PASS })
  });
  if (!response.ok) throw new Error(`登录失败 HTTP ${response.status}`);
  const cookies = typeof response.headers.getSetCookie === 'function'
    ? response.headers.getSetCookie() : [response.headers.get('set-cookie')].filter(Boolean);
  cookie = cookies.map(item => item.split(';')[0]).join('; ');
}

function runWorker() {
  const python = process.env.PYTHON || (process.platform === 'win32' ? 'python' : 'python3');
  const result = spawnSync(python, ['worker.py', '--once'], {
    cwd: path.join(root, 'services/model-service'),
    env: { ...process.env, WCS_GATEWAY_URL: BASE, MODEL_WORKER_TOKEN: TOKEN, MODEL_WORKER_NAME: 'publish-poc' },
    encoding: 'utf8'
  });
  if (result.stdout) process.stdout.write('  worker: ' + result.stdout.trim().split('\n').join('\n  worker: ') + '\n');
  if (result.status !== 0) throw new Error(`Worker 退出码 ${result.status}: ${result.stderr}`);
}

async function main() {
  await login();

  // 1) 造一个成功作业
  const form = new FormData();
  form.append('kind', 'dxf');
  form.append('file', new Blob([fs.readFileSync(FIXTURE)], { type: 'application/dxf' }), path.basename(FIXTURE));
  const asset = await must('POST', `/api/projects/${PROJECT}/modeling/assets`, form, '上传资产');
  const job = await must('POST', `/api/projects/${PROJECT}/modeling/jobs`, {
    assetId: asset.id, kind: 'dxf.parse', input: { sceneId: 'p2-scene', floors: [{ level: 1, name: '一层', elevation: 0 }] }
  }, '创建作业');

  let finished = null;
  for (let round = 0; round < 10 && !finished; round += 1) {
    runWorker();
    const current = await must('GET', `/api/projects/${PROJECT}/modeling/jobs/${job.id}`, undefined, '查询作业');
    if (['succeeded', 'failed', 'waiting_input', 'cancelled'].includes(current.status)) finished = current;
  }
  console.log(`作业 ${finished.id} → ${finished.status}`);
  if (finished.status !== 'succeeded') {
    console.error('作业未成功，不能导入草稿：', JSON.stringify(finished.error, null, 2));
    process.exit(1);
  }

  // 2) 导入为草稿（不可变）
  const imported = await must('POST', `/api/projects/${PROJECT}/modeling/import`,
    { jobId: finished.id, sceneId: 'p2-scene' }, '导入草稿');
  const draft = imported.info;
  console.log(`草稿 ${draft.version}（${draft.objectCount} 对象, ${draft.status}）`);
  if (draft.status !== 'draft') throw new Error('新导入版本必须是 draft');

  // 3) 同一版本重复导入必须被拒绝（不可覆盖）
  const duplicate = await api('POST', `/api/projects/${PROJECT}/modeling/import`,
    { jobId: finished.id, sceneId: 'p2-scene', version: draft.version });
  if (duplicate.status !== 400 || !String(duplicate.payload?.detail || '').includes('已存在')) {
    throw new Error(`同版本重复导入应被拒绝，实际 HTTP ${duplicate.status}`);
  }
  console.log('✓ 同版本重复导入被拒绝（不可变版本）');

  // 4) 变更集：改朝向 → 新草稿
  const detail = await must('GET',
    `/api/projects/${PROJECT}/modeling/scenes/${draft.version}?sceneId=p2-scene`, undefined, '读取草稿');
  const target = detail.sceneDocument.objects.find(item => item.kind === 'conveyor');
  const changeSet = {
    schemaVersion: 1, projectCode: PROJECT, changeSetId: 'p2-cs-1',
    baseVersion: draft.version, idempotencyKey: 'p2-poc-key-0001', author: 'sa', origin: 'manual',
    changes: [{ objectId: target.id, field: 'yawDeg', after: 90, unit: 'deg' }]
  };
  const changed = await must('POST',
    `/api/projects/${PROJECT}/modeling/scenes/${draft.version}/changes?sceneId=p2-scene`, changeSet, '应用变更集');
  console.log(`变更集应用 → ${changed.info.version}（${changed.applied} 条）`);
  if (changed.info.version === draft.version) throw new Error('变更集必须产生新版本');
  if (changed.info.parentVersion !== draft.version) throw new Error('新版本必须记录 baseVersion');

  // 5) 幂等：同 key 重放不再产生新版本
  const replay = await must('POST',
    `/api/projects/${PROJECT}/modeling/scenes/${draft.version}/changes?sceneId=p2-scene`, changeSet, '重放变更集');
  if (!replay.replayed) throw new Error('幂等重放应标记 replayed=true');
  if (replay.resultVersion !== changed.info.version) throw new Error('幂等重放应返回同一结果版本');
  console.log('✓ 幂等键重放返回同一结果版本');

  // 6) 过期基线必须拒绝（并发保护）
  const stale = await api('POST',
    `/api/projects/${PROJECT}/modeling/scenes/${draft.version}/changes?sceneId=p2-scene`,
    { ...changeSet, changeSetId: 'p2-cs-2', idempotencyKey: 'p2-poc-key-0002' });
  if (stale.status !== 409) throw new Error(`过期基线应返回 409，实际 ${stale.status}`);
  console.log('✓ 过期基线被拒绝（409）');

  // 7) 发布 → Runtime 读已发布版本
  const published = await must('POST',
    `/api/projects/${PROJECT}/modeling/scenes/${changed.info.version}/publish?sceneId=p2-scene`, undefined, '发布');
  if (published.status !== 'published') throw new Error('发布后状态应为 published');
  const live = await must('GET',
    `/api/projects/${PROJECT}/modeling/scenes/published?sceneId=p2-scene`, undefined, '读取已发布版本');
  if (live.info.version !== changed.info.version) throw new Error('published 指针未指向最新发布版本');
  const liveObject = live.sceneDocument.objects.find(item => item.id === target.id);
  if (Math.abs(liveObject.yawDeg - 90) > 1e-6) throw new Error('已发布文档未包含变更集改动');
  console.log(`✓ 发布 ${live.info.version}，Runtime 读到 yawDeg=${liveObject.yawDeg}`);

  // 8) 回退：重新发布旧版本
  const rollback = await must('POST',
    `/api/projects/${PROJECT}/modeling/scenes/${draft.version}/publish?sceneId=p2-scene`, undefined, '回退发布');
  if (rollback.status !== 'published') throw new Error('回退后旧版本应为 published');
  const afterRollback = await must('GET',
    `/api/projects/${PROJECT}/modeling/scenes/published?sceneId=p2-scene`, undefined, '回退后读取');
  if (afterRollback.info.version !== draft.version) throw new Error('回退后 published 指针未指向旧版本');
  console.log(`✓ 回退到 ${afterRollback.info.version}`);

  // 9) 版本列表包含全部版本且状态唯一
  const versions = await must('GET',
    `/api/projects/${PROJECT}/modeling/scenes?sceneId=p2-scene`, undefined, '版本列表');
  const publishedCount = versions.filter(item => item.status === 'published').length;
  if (publishedCount !== 1) throw new Error(`同时只能有一个 published 版本，实际 ${publishedCount}`);
  console.log(`✓ 版本列表 ${versions.length} 条，published 唯一`);

  console.log('PASS: 作业 → 草稿 → 变更集 → 发布 → Runtime 读取 → 回退 全链路通过。');
}

main().catch(error => {
  console.error('FAIL:', error.message);
  process.exit(1);
});
