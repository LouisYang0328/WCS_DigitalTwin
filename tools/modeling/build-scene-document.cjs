/* 把当前布局（旧 picture 数据）导出成 SceneDocument V1，用于 P1 的"等价场景"验证：
 * 同一份图纸数据 → 稳定对象身份 + 米制世界坐标 + 模板版本，加载器据此重建场景。
 *
 * 用法：node tools/modeling/build-scene-document.cjs [--check]
 *   --check  只比较生成结果与已有 scene.json 是否一致（不写文件），用于回归。
 *
 * 坐标：图纸单位不是毫米，1329 个图纸单位 = 40m（见 twin-scene.js 的 PLAN_SCALE）。
 * 平面 Y 按货架排距分段映射到世界 Z（createLegacyPlanProjection），与当前画面逐段对齐；
 * 新 CAD 通道走统一比例 + 旋转，不再使用这份分段投影。
 */
'use strict';

const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const root = path.resolve(__dirname, '..', '..');
const coordinates = require(path.join(root, 'assets/js/scene/coordinates.js'));
const identity = require(path.join(root, 'assets/js/scene/object-identity.js'));

const PROJECT = 'default';
const SCENE_ID = 'asrs-standard';
const VERSION = '1.0.0';
const TEMPLATE_VERSION = { conveyor: '1.0.0', rack: '1.0.0', crane: '1.0.0' };

// 与 assets/js/twin-scene.js 的 CFG / FLOOR_DEFS / PLAN_ROWS 保持一致。
const CFG = { aisles: 5, bays: 20, levels: 5, bayW: 2.0, levelH: 2.0, rackD: 1.15, aisleW: 1.9, pitch: 6.5 };
const LEN = CFG.bays * CFG.bayW;
const RACK_H = CFG.levels * CFG.levelH;
const ROW_OFF = CFG.aisleW / 2 + CFG.rackD / 2;
const FLOOR_RISE = RACK_H;
const PLAN_ROWS = [76, 155, 235, 328, 408, 501, 581, 674, 754, 847];
const PLAN_SCALE = LEN / (1756 - 427);
const PLAN_CENTER_X = 427;
const CONVEYOR_HEIGHT = 0.64;
const CONVEYOR_SURFACE = 0.56;
const FLOOR_DEFS = [
  { level: 1, name: '一层', label: '1F', elevation: 0 },
  { level: 2, name: '二层', label: '2F', elevation: FLOOR_RISE }
];

const aisleZ = index => (index - (CFG.aisles - 1) / 2) * CFG.pitch;
const rowZ = index => aisleZ(Math.floor(index / 2)) + (index % 2 ? ROW_OFF : -ROW_OFF);

function loadLayout() {
  const file = path.join(root, 'templates/asrs-standard/layout.js');
  const source = fs.readFileSync(file, 'utf8').replace(/\r\n/g, '\n');
  const sandbox = { window: {} };
  vm.runInNewContext(source, sandbox, { filename: 'layout.js' });
  const layout = sandbox.window.WCS_CONVEYOR_LAYOUT;
  if (!layout) throw new Error('layout.js 未暴露 window.WCS_CONVEYOR_LAYOUT');
  return { file, source, layout, hash: 'sha256:' + crypto.createHash('sha256').update(source).digest('hex') };
}

function buildDocument() {
  const { layout, hash } = loadLayout();
  const projection = coordinates.createLegacyPlanProjection({
    rows: PLAN_ROWS, scale: PLAN_SCALE, centerX: PLAN_CENTER_X, rowZ
  });

  const objects = [];
  for (const def of FLOOR_DEFS) {
    const segments = layout[def.level] || [];
    for (const segment of segments) {
      const x1 = (segment.x1 - PLAN_CENTER_X) * PLAN_SCALE;
      const x2 = (segment.x2 - PLAN_CENTER_X) * PLAN_SCALE;
      const z1 = projection.toWorld(segment.x1, segment.y1).z;
      const z2 = projection.toWorld(segment.x2, segment.y2).z;
      objects.push({
        id: identity.build({ project: PROJECT, floor: def.level, kind: 'conveyor', source: segment.id }),
        kind: 'conveyor',
        floor: String(def.level),
        templateId: 'conveyor',
        templateVersion: TEMPLATE_VERSION.conveyor,
        position: { x: round((x1 + x2) / 2), y: def.elevation, z: round((z1 + z2) / 2) },
        yawDeg: 0,
        size: {
          width: round(Math.max(Math.abs(x2 - x1) - 0.025, 0.15)),
          length: round(Math.max(Math.abs(z2 - z1) - 0.025, 0.15)),
          height: CONVEYOR_HEIGHT
        },
        params: { segment: segment.kind, surfaceHeight: CONVEYOR_SURFACE },
        source: { drawingNo: String(segment.id), entity: 'LWPOLYLINE', layer: 'CONV' },
        assumed: ['height']
      });
    }

    // 一个楼层一段连续货架（5 巷道 × 20 列 × 5 层），模板原点是底面中心，position 即落地点中心。
    objects.push({
      id: identity.build({ project: PROJECT, floor: def.level, kind: 'rack', source: 'RA' + def.label }),
      kind: 'rack',
      floor: String(def.level),
      templateId: 'rack',
      templateVersion: TEMPLATE_VERSION.rack,
      position: { x: round(LEN / 2), y: def.elevation, z: 0 },
      yawDeg: 0,
      size: {
        width: LEN,
        length: round((CFG.aisles - 1) * CFG.pitch + 2 * ROW_OFF),
        height: RACK_H
      },
      params: {
        aisles: CFG.aisles, bays: CFG.bays, levels: CFG.levels,
        bayW: CFG.bayW, levelH: CFG.levelH, rackD: CFG.rackD, aisleW: CFG.aisleW, pitch: CFG.pitch
      },
      source: { drawingNo: 'RA' + def.label, entity: 'BLOCK', layer: 'RACK' },
      assumed: ['levels']
    });
  }

  // 跨层堆垛机：身份不带楼层，运行实例只有一个，2F 看到的是同一个机构。
  for (let aisle = 0; aisle < CFG.aisles; aisle++) {
    const code = 'TC' + String(aisle + 1).padStart(2, '0');
    objects.push({
      id: identity.crossFloorId(PROJECT, 'crane', code),
      kind: 'crane',
      floor: identity.ANY_FLOOR,
      templateId: 'crane',
      templateVersion: TEMPLATE_VERSION.crane,
      position: { x: 0, y: 0, z: round(aisleZ(aisle)) },
      yawDeg: 0,
      size: { width: 1.8, length: LEN, height: RACK_H + FLOOR_RISE },
      params: { aisle, spansFloors: [1, 2], calibrationId: 'cal-' + code.toLowerCase() },
      source: { drawingNo: code, entity: 'INSERT', layer: 'CRANE' },
      assumed: []
    });
  }

  objects.sort((left, right) => left.id.localeCompare(right.id));

  const document = {
    schemaVersion: 1,
    projectCode: PROJECT,
    sceneId: SCENE_ID,
    version: VERSION,
    status: 'draft',
    source: {
      kind: 'legacy-layout',
      hash,
      note: '由 templates/asrs-standard/layout.js 导出的等价场景，坐标已换算为米制世界坐标'
    },
    coordinates: {
      unit: 'm',
      up: 'Y',
      handedness: 'right',
      yawUnit: 'deg-ccw',
      cadUnit: 'plan',
      cadScale: round(PLAN_SCALE, 6),
      cadFlipY: true,
      rotationDeg: 0,
      offset: { x: 0, y: 0, z: 0 },
      projection: 'legacy-plan',
      note: '图纸单位为平面图单位（1329 单位 = 40m）；对象位置已是世界坐标'
    },
    floors: FLOOR_DEFS.map(def => ({ level: def.level, name: def.name, elevation: def.elevation })),
    objects,
    warnings: [
      '1F 图纸缺少 1005/1030/1052/1098，不得凭空补编号',
      '货架层高与堆垛机高度为模板假定值，未经现场实测',
      '该文档由旧布局导出，未包含墙体、立柱与真实标高'
    ]
  };

  const audit = identity.audit(objects);
  if (!audit.ok) throw new Error('对象身份审计失败：' + JSON.stringify(audit));
  return document;
}

function round(value, digits = 4) {
  const factor = 10 ** digits;
  return Math.round(value * factor) / factor;
}

function main() {
  const document = buildDocument();
  const target = path.join(root, 'templates/asrs-standard/scene.json');
  const text = JSON.stringify(document, null, 2) + '\n';
  if (process.argv.includes('--check')) {
    const current = fs.existsSync(target) ? fs.readFileSync(target, 'utf8').replace(/\r\n/g, '\n') : '';
    if (current !== text) {
      console.error('scene.json 与生成结果不一致，请运行 node tools/modeling/build-scene-document.cjs 更新。');
      process.exit(1);
    }
    console.log(`PASS: scene.json 与布局等价（${document.objects.length} 个对象）。`);
    return;
  }
  fs.writeFileSync(target, text);
  const counts = document.objects.reduce((acc, item) => ({ ...acc, [item.kind]: (acc[item.kind] || 0) + 1 }), {});
  console.log(`写入 ${path.relative(root, target)}：${document.objects.length} 个对象 ${JSON.stringify(counts)}`);
}

main();
