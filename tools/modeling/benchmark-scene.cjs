/* P6 性能基线：SceneDocument 装配耗时与规模上限。
 *
 * 目的不是"跑分"，而是给出可复现的门槛：装配 5000 个输送段在开发机上应在秒级内完成，
 * 且内存/几何数量随对象线性增长。超出阈值就说明需要 LOD/批处理或拆场景。
 *
 * Run: node tools/modeling/benchmark-scene.cjs [对象数...]
 */
'use strict';

const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const root = path.resolve(__dirname, '..', '..');
const THREE = require(path.join(root, 'assets/three.min.js'));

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

function buildDocument(count) {
  const objects = [];
  const perRow = 50;
  for (let index = 0; index < count; index += 1) {
    const row = Math.floor(index / perRow);
    objects.push({
      id: `default:1:conveyor:${10000 + index}`,
      kind: 'conveyor',
      floor: '1',
      templateId: 'conveyor',
      templateVersion: '1.0.0',
      position: { x: (index % perRow) * 1.8, y: 0, z: -row * 2.4 },
      yawDeg: 0,
      size: { width: 1.6, length: 0.6, height: 0.64 },
      params: { segment: 'branch', surfaceHeight: 0.56 },
      source: { drawingNo: String(10000 + index) },
      assumed: ['height']
    });
  }
  return {
    schemaVersion: 1,
    projectCode: 'default',
    sceneId: 'benchmark',
    version: '1.0.0',
    status: 'draft',
    coordinates: { unit: 'm', up: 'Y', handedness: 'right', cadUnit: 'mm', cadScale: 0.001, cadFlipY: true },
    floors: [{ level: 1, name: '一层', elevation: 0 }],
    objects
  };
}

function triangles(group) {
  let total = 0;
  group.traverse(node => {
    if (!node.isMesh || !node.geometry) return;
    const geometry = node.geometry;
    const index = geometry.getIndex();
    const count = index ? index.count : (geometry.getAttribute('position')?.count ?? 0);
    const instances = node.isInstancedMesh ? node.count : 1;
    total += (count / 3) * instances;
  });
  return Math.round(total);
}

const sizes = process.argv.slice(2).map(Number).filter(value => Number.isFinite(value) && value > 0);
const targets = sizes.length ? sizes : [500, 1000, 5000];
const rows = [];

for (const count of targets) {
  const document = buildDocument(count);
  const memoryBefore = process.memoryUsage().heapUsed;
  const scene = new THREE.Scene();
  const started = process.hrtime.bigint();
  const session = loader.load(document, { parent: scene });
  const elapsedMs = Number(process.hrtime.bigint() - started) / 1e6;
  const heapMb = (process.memoryUsage().heapUsed - memoryBefore) / 1024 / 1024;
  const meshes = (() => { let total = 0; scene.traverse(node => { if (node.isMesh) total += 1; }); return total; })();
  const tri = triangles(session.group);
  session.dispose();
  rows.push({
    objects: session.summary.objects,
    ms: Math.round(elapsedMs),
    msPerObject: Number((elapsedMs / count).toFixed(3)),
    heapMb: Number(heapMb.toFixed(1)),
    meshes,
    triangles: tri,
    placeholders: session.summary.placeholders,
    warnings: session.summary.warnings.length
  });
}

console.table(rows);
const worst = rows.reduce((acc, row) => Math.max(acc, row.msPerObject), 0);
const slow = rows.filter(row => row.msPerObject > 5);
if (slow.length) {
  console.error(`FAIL: 装配耗时超过 5ms/对象：${JSON.stringify(slow)}`);
  process.exit(1);
}
console.log(`PASS: 装配 ${rows.length} 个规模点，最慢 ${worst.toFixed(3)} ms/对象（阈值 5ms/对象）。`);
const heavy = rows.filter(row => row.triangles > 20_000_000);
if (heavy.length) {
  console.warn('WARN: 三角面超过 2000 万的对象规模（装配不慢，但 GPU 侧会掉帧）：' +
    heavy.map(row => `${row.objects} 对象/${row.triangles} 面`).join('、') +
    '；需要 LOD 或按库区分场景。');
}
console.log('说明：这是 Node 端装配基线，不含 GPU 渲染；浏览器实测需结合 draw call 与帧率单独测量。');
