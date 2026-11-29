/* P3 端到端：建模入口 → 导入 → 绑定审查 → 发布门禁 → 已发布读取。
 *
 * 前置：网关（Workbench + MySQL + Worker 令牌）已启动。
 * 用法：
 *   MODEL_WORKER_TOKEN=... node tools/modeling/run-workbench-poc.cjs
 *
 * 脚本会临时为 default 项目打开 modeling 功能点，结束时恢复原状；测试账号会被删除。
 * 产生的场景版本/作业/资产需按 README 的清理步骤移除（脚本末尾会打印提示）。
 */
'use strict';

const { spawnSync } = require('node:child_process');
const fs = require('node:fs');
const path = require('node:path');

const root = path.resolve(__dirname, '..', '..');
const BASE = (process.env.WCS_GATEWAY_URL || 'http://127.0.0.1:5080').replace(/\/$/, '');
const PROJECT = process.env.WCS_PROJECT || 'default';
const TOKEN = process.env.MODEL_WORKER_TOKEN || '';
const FIXTURE = path.join(root, 'tests/fixtures/modeling/poc-rack-area.dxf');
let cookie = '';

function check(condition, message, payload) {
  if (condition) return;
  console.error('✗ ' + message);
  if (payload !== undefined) console.error(JSON.stringify(payload, null, 2));
  process.exit(1);
}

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

async function login(user = 'sa', pass = '0000') {
  const response = await fetch(`${BASE}/api/auth/login`, {
    method: 'POST', headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ username: user, password: pass })
  });
  check(response.ok, `登录失败：${user}`);
  const cookies = typeof response.headers.getSetCookie === 'function'
    ? response.headers.getSetCookie() : [response.headers.get('set-cookie')].filter(Boolean);
  cookie = cookies.map(item => item.split(';')[0]).join('; ');
}

function runWorker() {
  const python = process.env.PYTHON || (process.platform === 'win32' ? 'python' : 'python3');
  const result = spawnSync(python, ['worker.py', '--once'], {
    cwd: path.join(root, 'services/model-service'),
    env: { ...process.env, WCS_GATEWAY_URL: BASE, MODEL_WORKER_TOKEN: TOKEN, MODEL_WORKER_NAME: 'workbench-poc' },
    encoding: 'utf8'
  });
  check(result.status === 0, `Worker 退出码 ${result.status}: ${result.stderr}`);
}

async function main() {
  if (!TOKEN) { console.error('请设置 MODEL_WORKER_TOKEN'); process.exit(2); }
  await login();

  // 1) 打开 modeling 功能点，检查能力下发与页面路由
  // 项目没有单条 GET,功能点以 capabilities 的实际下发值为准(缺 modeling 键表示未开启)。
  const before = (await api('GET', `/api/projects/${PROJECT}/capabilities`)).payload;
  const featureBefore = { ...before.features };
  await api('PUT', `/api/projects/${PROJECT}`, { features: { ...featureBefore, modeling: true } });
  const capabilities = (await api('GET', `/api/projects/${PROJECT}/capabilities`)).payload;
  check(capabilities.pages.some(page => page.key === 'modeling'), '能力未下发建模页面', capabilities.pages);
  check(capabilities.nav.some(group => group.key === 'modeling'), '导航注册表未出现建模分组', capabilities.nav);
  const page = await fetch(`${BASE}/p/${PROJECT}/modeling`, { headers: { cookie } });
  check(page.status === 200, `建模页面路由应 200，实际 ${page.status}`);
  console.log('✓ 能力下发与页面路由：/p/' + PROJECT + '/modeling');

  // 2) 生成一个成功作业并导入草稿
  const form = new FormData();
  form.append('kind', 'dxf');
  form.append('file', new Blob([fs.readFileSync(FIXTURE)], { type: 'application/dxf' }), path.basename(FIXTURE));
  const asset = (await api('POST', `/api/projects/${PROJECT}/modeling/assets`, form)).payload;
  const job = (await api('POST', `/api/projects/${PROJECT}/modeling/jobs`, {
    assetId: asset.id, kind: 'dxf.parse', input: { sceneId: 'p3-scene', floors: [{ level: 1, name: '一层', elevation: 0 }] }
  })).payload;
  let finished = null;
  for (let round = 0; round < 10 && !finished; round += 1) {
    runWorker();
    const current = (await api('GET', `/api/projects/${PROJECT}/modeling/jobs/${job.id}`)).payload;
    if (['succeeded', 'failed', 'waiting_input', 'cancelled'].includes(current.status)) finished = current;
  }
  check(finished && finished.status === 'succeeded', '作业未成功', finished?.error);
  const imported = (await api('POST', `/api/projects/${PROJECT}/modeling/import`,
    { jobId: finished.id, sceneId: 'p3-scene' })).payload;
  const version = imported.info.version;
  const scene = (await api('GET',
    `/api/projects/${PROJECT}/modeling/scenes/${version}?sceneId=p3-scene`)).payload.sceneDocument;
  console.log(`✓ 草稿 ${version}（${scene.objects.length} 对象）`);

  // 3) 绑定：先跨层堆垛机，再验证业务编号唯一
  const crane = scene.objects.find(item => item.floor === '*');
  const conveyor = scene.objects.find(item => item.kind === 'conveyor');
  const bind = (objectId, body) => api('PUT',
    `/api/projects/${PROJECT}/modeling/bindings/${encodeURIComponent(objectId)}?sceneId=p3-scene`, body);
  const first = await bind(crane.id, {
    businessCode: 'TC01', gatewayId: 'tc-01', protocol: 's7', status: 'confirmed'
  });
  check(first.status === 200, '跨层堆垛机绑定失败', first.payload);
  check(first.payload.summary.crossFloorUnbound.length === 0, '跨层设备仍报未绑定', first.payload.summary);

  const conflict = await bind(conveyor.id, {
    businessCode: 'TC01', gatewayId: 'cv-01', protocol: 's7', status: 'draft'
  });
  check(conflict.status === 400 && String(conflict.payload.detail).includes('已绑定'),
    '业务编号重复应被拒绝', conflict.payload);
  console.log('✓ 绑定：跨层设备单实例 + 业务编号唯一');

  // 4) 发布门禁：未绑定设备需显式确认
  const blocked = await api('POST',
    `/api/projects/${PROJECT}/modeling/scenes/${version}/publish?sceneId=p3-scene`);
  check(blocked.status === 409, '存在未绑定对象时应阻断发布', blocked.payload);
  const published = await api('POST',
    `/api/projects/${PROJECT}/modeling/scenes/${version}/publish?sceneId=p3-scene&allowUnbound=true`);
  check(published.status === 200 && published.payload.info.status === 'published',
    '显式确认后应可发布', published.payload);
  const live = await api('GET', `/api/projects/${PROJECT}/modeling/scenes/published?sceneId=p3-scene`);
  check(live.status === 200 && live.payload.info.version === version, '已发布版本读取不一致', live.payload);
  console.log(`✓ 发布门禁与 Runtime 读取：${live.payload.info.version}`);

  // 5) 客户角色：能读已发布，不能进建模接口
  await api('POST', '/api/users', {
    username: 'p3viewer', displayName: 'P3 viewer', role: 'viewer', password: 'P3check#1'
  });
  const adminCookie = cookie;
  await login('p3viewer', 'P3check#1');
  const viewerCapabilities = (await api('GET', `/api/projects/${PROJECT}/capabilities`)).payload;
  check(!viewerCapabilities.pages.some(page => page.key === 'modeling'), '客户不应看到建模入口');
  const viewerLive = await api('GET', `/api/projects/${PROJECT}/modeling/scenes/published?sceneId=p3-scene`);
  check(viewerLive.status === 200, '客户应能读取已发布场景', viewerLive.payload);
  const viewerBindings = await api('GET', `/api/projects/${PROJECT}/modeling/bindings?sceneId=p3-scene`);
  check(viewerBindings.status === 403, '客户不应读取绑定清单', viewerBindings.payload);
  cookie = adminCookie;
  const users = (await api('GET', '/api/users')).payload;
  const viewer = users.find(item => item.username === 'p3viewer');
  if (viewer) await api('DELETE', `/api/users/${viewer.id}`);
  console.log('✓ 权限矩阵：客户只读已发布场景，建模与绑定接口 403');

  // 6) 恢复功能点（保留测试数据以便人工查看，清理步骤见报告）
  await api('PUT', `/api/projects/${PROJECT}`, { features: featureBefore });
  console.log('PASS: 建模工作台 → 导入 → 绑定 → 发布门禁 → Runtime 读取 全链路通过。');
  console.log('提示：测试数据留在 model_scenes/model_bindings 与 data/projects/' + PROJECT + '/modeling/，验收后可清理。');
}

main().catch(error => {
  console.error('FAIL:', error.message);
  process.exit(1);
});
