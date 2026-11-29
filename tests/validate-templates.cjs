/* 模板定义一致性回归（P2-06）。
 *
 * 目的：模板定义写了两处——`templates/asrs-standard/equipment-templates.json`（可交付、可审计）
 * 与 `assets/js/scene/equipment-factories.js`（运行时真正生效）。两处一旦漂移，
 * 就会出现"文档说 0.25–2.0 米，运行时却接受任何值"。本脚本双向比对并验证参数校验行为。
 *
 * Run with: node tests/validate-templates.cjs
 */
'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const root = path.resolve(__dirname, '..');
const definitionFile = path.join(root, 'templates/asrs-standard/equipment-templates.json');
const definitions = JSON.parse(fs.readFileSync(definitionFile, 'utf8'));
const factoriesApi = require(path.join(root, 'assets/js/scene/equipment-factories.js'));
const factories = factoriesApi.create({ THREE: { REVISION: '149' }, globals: {} });

assert.equal(definitions.schemaVersion, 1, '模板定义必须带 schemaVersion');
assert.match(definitions.projectCode, /^[a-z0-9][a-z0-9-]{1,31}$/, '项目编码不合法');
assert.ok(Array.isArray(definitions.templates) && definitions.templates.length >= 3, '至少定义三类模板');

const byId = new Map(definitions.templates.map(item => [item.templateId, item]));
assert.equal(byId.size, definitions.templates.length, '模板 ID 不得重复');

for (const definition of definitions.templates) {
  assert.match(definition.templateId, /^[a-z][a-z0-9-]{0,31}$/, `${definition.templateId} 标识不合法`);
  assert.match(definition.version, /^\d+\.\d+\.\d+$/, `${definition.templateId} 版本需为三段式`);
  assert.equal(definition.origin === 'bottom-center' || definition.origin === 'datum-left', true,
    `${definition.templateId} 原点必须显式声明`);
  assert.ok(Array.isArray(definition.engine.compatible) && definition.engine.compatible.length > 0,
    `${definition.templateId} 必须声明兼容引擎`);
  assert.ok(definition.params && definition.params.schema && Array.isArray(definition.params.required),
    `${definition.templateId} 缺少参数契约`);

  const runtime = factories.templates[definition.templateId];
  assert.ok(runtime, `运行时缺少模板 ${definition.templateId}`);
  assert.equal(runtime.version, definition.version, `${definition.templateId} 版本不一致`);
  assert.equal(runtime.origin, definition.origin, `${definition.templateId} 原点不一致`);
  assert.equal(runtime.kind, definition.kind, `${definition.templateId} 类型不一致`);

  const required = new Set(definition.params.required);
  for (const [name, rule] of Object.entries(definition.params.schema)) {
    const runtimeRule = runtime.params[name];
    assert.ok(runtimeRule, `${definition.templateId}.${name} 运行时缺少参数定义`);
    assert.equal(runtimeRule.min, rule.min, `${definition.templateId}.${name} 下限不一致`);
    assert.equal(runtimeRule.max, rule.max, `${definition.templateId}.${name} 上限不一致`);
    if (rule.enum) assert.deepEqual(runtimeRule.enum, rule.enum, `${definition.templateId}.${name} 枚举不一致`);
    if (required.has(name)) assert.equal(runtimeRule.required, true, `${definition.templateId}.${name} 必填标记不一致`);
  }
  for (const name of Object.keys(runtime.params)) {
    assert.ok(definition.params.schema[name], `${definition.templateId}.${name} 只存在于运行时`);
  }
  assert.deepEqual((runtime.ports || []).map(port => port.id),
    (definition.ports || []).map(port => port.id), `${definition.templateId} 端口不一致`);
  assert.deepEqual((runtime.dynamicNodes || []).map(node => `${node.name}:${node.axis}`),
    (definition.dynamicNodes || []).map(node => `${node.name}:${node.axis}`), `${definition.templateId} 机构节点不一致`);
}

// 参数校验行为：缺必填、越界、枚举外三种都要报出来，且不抛异常。
const conveyor = factories.templates.conveyor;
const missing = factories.validateParams(conveyor, {});
assert.deepEqual(missing.filter(issue => issue.code === 'TEMPLATE_PARAM_MISSING').map(issue => issue.param).sort(),
  ['segment', 'surfaceHeight'], '缺少必填参数必须逐项报告');

const outOfRange = factories.validateParams(conveyor, { surfaceHeight: 5, segment: 'branch' });
assert.equal(outOfRange.length, 1, '越界参数只应报一条');
assert.equal(outOfRange[0].code, 'TEMPLATE_PARAM_RANGE', '越界参数错误码不对');
assert.equal(outOfRange[0].max, 2, '越界报告必须带边界值');

const badEnum = factories.validateParams(conveyor, { surfaceHeight: 0.56, segment: 'spiral' });
assert.equal(badEnum[0].code, 'TEMPLATE_PARAM_ENUM', '枚举外取值必须报告');

const rackOk = factories.validateParams(factories.templates.rack, { aisles: 5, bays: 20, levels: 5 });
assert.equal(rackOk.length, 0, '合法参数不应产生问题');

const rackFloat = factories.validateParams(factories.templates.rack, { aisles: 5.5, bays: 20, levels: 5 });
assert.equal(rackFloat[0].code, 'TEMPLATE_PARAM_TYPE', '整型参数收到小数必须报告');

// 版本不符必须拒绝（不能"运行最新代码"）。
assert.throws(() => factories.resolveTemplate('conveyor', '9.9.9', 'conveyor'), /版本不匹配/);
assert.throws(() => factories.resolveTemplate('unknown', '1.0.0', 'conveyor'), /未登记的模板/);

console.log('PASS: 模板定义（JSON）与运行时注册表一致：版本、原点、参数边界、端口与机构节点。');
console.log('PASS: 参数校验覆盖缺失/越界/类型/枚举，版本不符与未知模板会拒绝加载。');
