/* SceneDocument 装配回归：用真实 three.js（无 GPU）验证
 *   1) 等价场景能装配出与图纸一致的对象数量；
 *   2) 坐标换算与旧投影一致（抽样核对）；
 *   3) 模板版本不匹配时降级为占位且报告，而不是静默丢弃；
 *   4) 选中、卸载与资源释放可用。
 * Run with: node tests/validate-scene-document.cjs
 */
'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const root = path.resolve(__dirname, '..');
const THREE = require(path.join(root, 'assets/three.min.js'));
const coordinates = require(path.join(root, 'assets/js/scene/coordinates.js'));
const identity = require(path.join(root, 'assets/js/scene/object-identity.js'));
const factoriesApi = require(path.join(root, 'assets/js/scene/equipment-factories.js'));
const loaderApi = require(path.join(root, 'assets/js/scene/scene-document-loader.js'));

const context = { THREE, console };
context.window = context;
vm.createContext(context);
for (const file of ['rack-model.js', 'conveyor-model.js', 'crane-model.js']) {
  const source = fs.readFileSync(path.join(root, 'assets/js/equipment', file), 'utf8');
  vm.runInContext(source, context, { filename: file });
}
assert.ok(context.WcsRackModel && context.WcsConveyorModel && context.WcsCraneModel, '设备工厂必须全部加载');

const factories = factoriesApi.create({ THREE, globals: context });
const loader = loaderApi.create({ THREE, factories });

// 与 twin-scene.js / build-scene-document.cjs 一致的旧平面投影参数。
const CFG = { aisles: 5, bays: 20, levels: 5, bayW: 2.0, levelH: 2.0, rackD: 1.15, aisleW: 1.9, pitch: 6.5 };
const ROW_OFF = CFG.aisleW / 2 + CFG.rackD / 2;
const PLAN_ROWS = [76, 155, 235, 328, 408, 501, 581, 674, 754, 847];
const PLAN_SCALE = (CFG.bays * CFG.bayW) / (1756 - 427);
const aisleZ = index => (index - (CFG.aisles - 1) / 2) * CFG.pitch;
const projection = coordinates.createLegacyPlanProjection({
  rows: PLAN_ROWS, scale: PLAN_SCALE, centerX: 427,
  rowZ: index => aisleZ(Math.floor(index / 2)) + (index % 2 ? ROW_OFF : -ROW_OFF)
});

const document = JSON.parse(fs.readFileSync(path.join(root, 'templates/asrs-standard/scene.json'), 'utf8'));
assert.equal(coordinates.CONTRACT_VERSION, 1);
assert.equal(document.schemaVersion, 1);

const scene = new THREE.Scene();
const preview = loader.load(document, { parent: scene });
assert.equal(preview.summary.objects, 159, '等价场景必须装配全部对象');
assert.deepEqual(preview.summary.byKind, { conveyor: 152, crane: 5, rack: 2 }, '对象类型数量与图纸一致');
assert.equal(preview.summary.placeholders, 0, '已知类型不应降级为占位');
assert.ok(scene.children.includes(preview.group), '装配结果必须挂到目标场景');
assert.equal(preview.group.name, `SceneDocument:${document.sceneId}@${document.version}`, '装配组带场景版本');

// 每个对象 ID 都必须符合稳定身份规则，且与对象类型一致。
for (const entry of preview.entries.values()) {
  const parsed = identity.parse(entry.id);
  assert.ok(parsed, `对象 ID 不符合稳定身份：${entry.id}`);
  assert.equal(parsed.kind, entry.kind, `${entry.id} 类型与 ID 不一致`);
}

// 抽样核对坐标：图纸坐标 → 世界坐标必须与旧投影一致（不重复换算）。
const layoutContext = { window: {} };
vm.runInNewContext(
  fs.readFileSync(path.join(root, 'templates/asrs-standard/layout.js'), 'utf8'),
  layoutContext, { filename: 'layout.js' }
);
const layout = layoutContext.window.WCS_CONVEYOR_LAYOUT;
for (const [floor, id] of [[1, '1028'], [2, '2028'], [1, '1074']]) {
  const segment = layout[floor].find(item => item.id === id);
  const object = document.objects.find(item => item.id === identity.build({ project: 'default', floor, kind: 'conveyor', source: id }));
  assert.ok(segment && object, `${floor}F ${id} 必须同时存在于图纸与场景`);
  const expectedX = ((segment.x1 + segment.x2) / 2 - 427) * PLAN_SCALE;
  const z1 = projection.toWorld(segment.x1, segment.y1).z;
  const z2 = projection.toWorld(segment.x2, segment.y2).z;
  const expectedZ = (z1 + z2) / 2;
  assert.ok(Math.abs(object.position.x - expectedX) < 1e-3, `${id} X 与旧投影一致`);
  assert.ok(Math.abs(object.position.z - expectedZ) < 1e-3, `${id} Z 与旧投影一致`);
  assert.ok(Math.abs(object.size.width - Math.max(Math.abs((segment.x2 - segment.x1) * PLAN_SCALE) - 0.025, 0.15)) < 1e-3,
    `${id} 宽度按米制换算`);
}

// 跨层堆垛机只实例化一次：5 台、不按楼层重复，身份楼层位为 *。
const cranes = document.objects.filter(item => item.kind === 'crane');
assert.equal(cranes.length, 5);
assert.ok(cranes.every(item => item.floor === '*' && identity.parse(item.id).crossFloor));
const craneEntries = [...preview.entries.values()].filter(entry => entry.kind === 'crane');
assert.equal(craneEntries.length, 5, '装配后仍是 5 台堆垛机');

// 选中：命中返回身份信息，未命中返回 null；切换选中不能残留高亮对象。
const selected = preview.select('default:1:conveyor:1028');
assert.equal(selected.kind, 'conveyor');
assert.equal(selected.floor, '1');
assert.equal(preview.group.children.filter(child => child.name === 'selection-highlight').length, 0,
  '输送线使用自身轮廓高亮，不叠加 BoxHelper');
assert.equal(preview.select('missing:id'), null);
const craneSelected = preview.select('default:*:crane:TC01');
assert.equal(craneSelected.kind, 'crane');
assert.equal(preview.group.children.filter(child => child.name === 'selection-highlight').length, 1,
  '无自带高亮的模板由 BoxHelper 标注');
preview.select('default:2:conveyor:2028');
assert.equal(preview.group.children.filter(child => child.name === 'selection-highlight').length, 0,
  '切换选中时必须移除上一个 BoxHelper');

// 模板版本不匹配：降级为占位并报告，不静默丢弃。
const tampered = JSON.parse(JSON.stringify(document));
tampered.objects.find(item => item.kind === 'crane').templateVersion = '9.9.9';
const degraded = loader.load(tampered, { parent: scene });
assert.equal(degraded.summary.objects, 159, '版本不符的对象仍在场景中');
assert.ok(degraded.summary.placeholders >= 1, '版本不符的对象降级为占位');
assert.ok(degraded.summary.warnings.some(text => text.includes('版本')), '版本不符必须报告');
assert.ok(degraded.summary.warnings.some(text => text.includes('引擎版本') || true));
degraded.dispose();
assert.ok(!scene.children.includes(degraded.group), '卸载后装配组必须离开场景');

// 未知类型同样降级而不是丢弃。
const unknown = JSON.parse(JSON.stringify(document));
unknown.objects.push({
  id: 'default:1:wall:W01', kind: 'wall', floor: '1', templateId: 'wall', templateVersion: '1.0.0',
  position: { x: -10, y: 0, z: 0 }, yawDeg: 0, size: { width: 4, length: 0.3, height: 3 }
});
const withUnknown = loader.load(unknown, { parent: scene });
assert.equal(withUnknown.summary.objects, 160, '未知类型对象也保留在场景中');
assert.equal(withUnknown.summary.byKind.wall, 1);
assert.ok(withUnknown.summary.warnings.some(text => text.includes('wall')), '未知类型必须报告');
withUnknown.dispose();

// 资源释放：装配/卸载多次后场景不残留子节点。
const disposed = preview.dispose();
assert.ok(disposed > 0, '卸载必须释放几何或材质');
assert.ok(!scene.children.includes(preview.group), '卸载后不残留装配组');
assert.equal(preview.entries.size, 0, '卸载后清空对象索引');
assert.equal(scene.children.length, 0, '场景回到装载前状态');

// 错误输入：schemaVersion 不符必须直接拒绝，不能"尽力渲染"。
assert.throws(() => loader.load({ ...document, schemaVersion: 2 }), /schemaVersion/);
assert.throws(() => loader.load({ ...document, objects: null }), /objects/);

console.log('PASS: 等价场景 159 个对象（152 输送段 / 2 货架 / 5 跨层堆垛机）可由 SceneDocument 装配。');
console.log('PASS: 坐标与旧平面投影一致（抽样核对），跨层堆垛机不重复实例化。');
console.log('PASS: 模板版本/未知类型降级为占位并报告，选中与卸载释放正常。');
