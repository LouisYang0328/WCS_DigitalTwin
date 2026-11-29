/* 建模工作台 / 项目管理共享层回归。
 *
 * 覆盖三件事：
 *  1. apiRequest 对 FormData 不注入 Content-Type、401 统一派发会话失效事件；
 *  2. 共享格式化函数在异常输入下的行为（无效日期、负数大小等）；
 *  3. 前后端校验常量与场景 ID 接口的契约一致性，防止后续改动单边漂移。
 *
 * Run with: node tests/validate-admin-modeling.mjs
 */
'use strict';

import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '..');
const read = relative => fs.readFileSync(path.join(root, relative), 'utf8');
const moduleUrl = relative => pathToFileURL(path.join(root, relative)).href;

/* ---------- 1. 统一请求层 ---------- */
let lastCall = null;
const dispatched = [];
globalThis.window = { dispatchEvent: event => dispatched.push(event.type) };
globalThis.CustomEvent = class { constructor(type) { this.type = type; } };
globalThis.fetch = async (url, options) => {
  lastCall = { url, options };
  if (url === '/unauthorized') {
    return { ok: false, status: 401, json: async () => ({ detail: '登录已失效' }) };
  }
  return { ok: true, status: 200, json: async () => ({ ok: true }) };
};

const { apiRequest } = await import(moduleUrl('web/src/api.js'));

await apiRequest('/json', { method: 'POST', body: JSON.stringify({ a: 1 }) });
assert.equal(lastCall.options.headers['Content-Type'], 'application/json',
  'JSON 请求必须带 JSON Content-Type');

const form = new FormData();
form.append('file', new Blob(['x']), 'a.dxf');
await apiRequest('/upload', { method: 'POST', body: form });
assert.equal(lastCall.options.headers['Content-Type'], undefined,
  'FormData 不能注入 Content-Type，multipart 边界由浏览器生成');

await assert.rejects(
  () => apiRequest('/unauthorized'),
  error => error.status === 401 && error.message === '登录已失效' &&
    dispatched.includes('wcs:unauthorized'),
  '401 必须带 status/detail 并派发 wcs:unauthorized'
);

/* ---------- 2. 共享格式化工具 ---------- */
const { formatTime, formatSize, prettyJson, fileExtension, statusTone } = await import(
  moduleUrl('web/src/utils/format.js'));
assert.equal(formatTime(''), '-');
assert.equal(formatTime('not-a-date'), 'not-a-date', '无效日期回退原文，不能显示 Invalid Date');
assert.equal(formatSize(1048576), '1.0 MB');
assert.equal(formatSize(2048), '2 KB');
assert.equal(formatSize(-1), '-');
assert.equal(prettyJson({ a: 1 }), '{\n  "a": 1\n}');
assert.equal(fileExtension('floor.DXF'), 'DXF');
assert.equal(statusTone('failed'), 'bad');
assert.equal(statusTone('published'), 'ok');
assert.equal(statusTone('unknown'), '');

/* ---------- 3. 前后端契约一致性 ---------- */
const admin = read('web/src/views/ProjectAdminView.vue');
const modeling = read('web/src/views/ModelingView.vue');
const validator = read('backend/WcsGateway/data/ProjectModelConfig.cs');
const cadStore = read('backend/WcsGateway/Configuration/CadFileStore.cs');
const modelingEndpoints = read('backend/WcsGateway/Api/ModelingEndpoints.cs');

const csharpNumber = name => {
  const match = validator.match(new RegExp(`public const int ${name} = (\\d+);`));
  assert.ok(match, `C# 中缺少常量 ${name}`);
  return Number(match[1]);
};
const vueNumber = name => {
  const match = admin.match(new RegExp(`const ${name} = (\\d+);`));
  assert.ok(match, `Vue 中缺少常量 ${name}`);
  return Number(match[1]);
};
assert.equal(vueNumber('MAX_FLOORS'), csharpNumber('MaxFloors'), '楼层上限前后端必须一致');
assert.equal(vueNumber('MAX_ZONES'), csharpNumber('MaxZones'), '库区上限前后端必须一致');
assert.match(admin, /const CAD_MAX_BYTES = 50 \* 1024 \* 1024;/, '前端 CAD 上限应为 50 MB');
assert.match(cadStore, /MaxFileBytes = 50L \* 1024 \* 1024;/, '服务端 CAD 上限应为 50 MB');

assert.match(modeling, /\/scenes\/ids/, '场景下拉必须走轻量 /scenes/ids');
assert.match(modelingEndpoints, /MapGet\("\/ids"/, '后端必须注册 /scenes/ids');
assert.match(modeling, /<select v-model="requestedScene"/, '当前场景必须是可选择的下拉，而非纯文本输入');
assert.match(modeling, /value="__new__"/, '场景下拉必须保留「＋新建场景…」入口');
assert.match(modeling, /creatingScene/, '新建场景态必须有独立逻辑');
assert.match(modeling, /onScenePick/, '选中已有场景应立即切换');
assert.ok(!/list="modeling-scenes"/.test(modeling), '不再用 datalist 承载场景选择');
assert.ok(!/const bindingRows = computed/.test(modeling),
  '绑定表格不能再用 computed 承载 v-model（编辑会被重算冲掉）');
assert.ok(!/fetch\(/.test(modeling) && !/fetch\(/.test(admin),
  '两个视图不应再有原生 fetch 上传，统一走 apiRequest');

console.log('建模工作台 / 项目管理共享层回归通过');
