/* 建模坐标契约（浏览器与 Node 工具共用）。
 *
 * 场景坐标系固定为：米制、Y 轴向上、右手系；平面（CAD/图纸）X 向右、Y 向上，
 * 因此 CAD 的 Y 要翻到世界坐标的 -Z 方向。旋转一律以"绕世界 Y 轴、逆时针为正"的
 * yaw 角描述，四元数按 three.js 的 (x, y, z, w) 顺序输出。楼层只改变世界 Y 标高，
 * 不改变平面投影——这是"同一平面位置上下叠放"的实现基础。
 *
 * PLC 标定（堆垛机行走/提升的脉冲换算）不属于本契约：PLC 标定描述设备内部运动，
 * 单位与零点由设备决定，不能与场景米制混用。两者只在机构节点上用 "calibrationId" 关联。
 */
(function (root, factory) {
  const api = factory();
  root.WcsSceneCoordinates = api;
  if (typeof module === 'object' && module.exports) module.exports = api;
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  const CONTRACT_VERSION = 1;
  const DEFAULT_TOLERANCE = 0.005; // 数值目标：干净矢量样本关键点偏差 ≤5mm
  const KIND_LABEL = { m: 1, mm: 0.001, cm: 0.01, plan: 1 };

  function number(value, name) {
    const parsed = typeof value === 'number' ? value : Number(value);
    if (!Number.isFinite(parsed)) throw new Error(`${name} 必须是有限数值，收到 ${value}`);
    return parsed;
  }

  function point(value, name) {
    const source = value || {};
    return {
      x: number(source.x === undefined ? 0 : source.x, `${name}.x`),
      y: number(source.y === undefined ? 0 : source.y, `${name}.y`),
      z: number(source.z === undefined ? 0 : source.z, `${name}.z`)
    };
  }

  function normalizeUnits(unit) {
    const key = String(unit || 'mm').toLowerCase();
    const scale = KIND_LABEL[key];
    if (scale === undefined) throw new Error(`不支持的长度单位 ${unit}；可用：mm、cm、m`);
    return { unit: key, scale };
  }

  /* 场景坐标契约：CAD 单位与比例、平面旋转、平移、楼层标高。
   * 未显式给出 cadScale 时按 cadUnit 推导（mm→0.001），避免"米/毫米"二次换算。 */
  function createCrs(input) {
    const source = input || {};
    const units = normalizeUnits(source.cadUnit);
    // 图纸单位没有通用换算：必须显式给 cadScale，不能按 1:1 猜。
    if (units.unit === 'plan' && source.cadScale === undefined)
      throw new Error('cadUnit=plan 时必须显式给出 cadScale（40m / 1329 图纸单位 ≈ 0.0301）');
    const scale = source.cadScale === undefined ? units.scale : number(source.cadScale, 'cadScale');
    if (!(scale > 0)) throw new Error('cadScale 必须大于 0');
    if (source.unit && String(source.unit).toLowerCase() !== 'm')
      throw new Error('场景长度单位固定为 m，不再支持其他单位');
    if (source.up && String(source.up).toUpperCase() !== 'Y') throw new Error('场景上方向固定为 Y');
    if (source.handedness && String(source.handedness).toLowerCase() !== 'right')
      throw new Error('场景坐标系固定为右手系');
    return {
      contract: CONTRACT_VERSION,
      unit: 'm',
      up: 'Y',
      handedness: 'right',
      yawUnit: 'deg-ccw',
      cadUnit: units.unit,
      cadScale: scale,
      cadFlipY: source.cadFlipY !== false,
      rotationDeg: number(source.rotationDeg === undefined ? 0 : source.rotationDeg, 'rotationDeg'),
      offset: point(source.offset, 'offset'),
      floorElevation: number(source.floorElevation === undefined ? 0 : source.floorElevation, 'floorElevation')
    };
  }

  /* 绕世界 Y 轴旋转（右手系，逆时针为正）：
   *   x' = x·cosθ + z·sinθ
   *   z' = -x·sinθ + z·cosθ
   * 与 three.js Object3D.rotation.y 一致，便于把 yaw 直接交给引擎。 */
  function rotateXZ(x, z, deg) {
    if (!deg) return { x, z };
    const rad = deg * Math.PI / 180;
    const cos = Math.cos(rad), sin = Math.sin(rad);
    return { x: x * cos + z * sin, z: -x * sin + z * cos };
  }

  function cadToWorld(cad, crs) {
    const system = crs && crs.cadScale ? crs : createCrs(crs);
    const source = point(cad, 'cad');
    const planarX = source.x * system.cadScale;
    const planarY = source.y * system.cadScale;
    const rotated = rotateXZ(planarX, system.cadFlipY ? -planarY : planarY, system.rotationDeg);
    return {
      x: rotated.x + system.offset.x,
      y: source.z * system.cadScale + system.offset.y + system.floorElevation,
      z: rotated.z + system.offset.z
    };
  }

  function worldToCad(world, crs) {
    const system = crs && crs.cadScale ? crs : createCrs(crs);
    const source = point(world, 'world');
    const planar = rotateXZ(source.x - system.offset.x, source.z - system.offset.z, -system.rotationDeg);
    return {
      x: planar.x / system.cadScale,
      y: (system.cadFlipY ? -planar.z : planar.z) / system.cadScale,
      z: (source.y - system.offset.y - system.floorElevation) / system.cadScale
    };
  }

  /* yaw → three.js 四元数（x, y, z, w）。不做欧拉角拼接，避免顺序歧义。 */
  function yawQuaternion(deg) {
    const rad = number(deg === undefined ? 0 : deg, 'yaw') * Math.PI / 180;
    return [0, Math.sin(rad / 2), 0, Math.cos(rad / 2)];
  }

  /* 旧平面图的非等比投影：图纸 Y 按货架排距分段映射到世界 Z。
   * 新 CAD 通道不用它（用 createCrs 的统一比例），保留是为了把现有布局
   * 无损迁移成 SceneDocument——迁移结果必须与当前画面逐段对齐。 */
  function createLegacyPlanProjection(options) {
    const source = options || {};
    const rows = (source.rows || []).map((value, index) => number(value, `rows[${index}]`));
    if (rows.length < 2) throw new Error('旧平面投影至少需要两排货架基准行');
    for (let i = 1; i < rows.length; i++)
      if (!(rows[i] > rows[i - 1])) throw new Error('rows 必须严格递增');
    const rowZ = typeof source.rowZ === 'function' ? source.rowZ : (i) => i;
    const scale = number(source.scale, 'scale');
    const centerX = number(source.centerX === undefined ? 0 : source.centerX, 'centerX');
    if (!(scale > 0)) throw new Error('scale 必须大于 0');
    const zByRow = rows.map((_, index) => number(rowZ(index), `rowZ(${index})`));
    for (let i = 1; i < zByRow.length; i++)
      if (!(zByRow[i] > zByRow[i - 1])) throw new Error('rowZ 必须随行号递增');

    function segmentFor(y) {
      let index = 0;
      while (index < rows.length - 2 && y > rows[index + 1]) index += 1;
      return index;
    }

    return {
      scale,
      rows: rows.slice(),
      toWorld(x, y) {
        const index = segmentFor(number(y, 'planY'));
        const t = (y - rows[index]) / (rows[index + 1] - rows[index]);
        return {
          x: (number(x, 'planX') - centerX) * scale,
          z: zByRow[index] + t * (zByRow[index + 1] - zByRow[index])
        };
      },
      toPlan(x, z) {
        const target = number(z, 'worldZ');
        let index = 0;
        while (index < zByRow.length - 2 && target > zByRow[index + 1]) index += 1;
        const t = (target - zByRow[index]) / (zByRow[index + 1] - zByRow[index]);
        return {
          x: number(x, 'worldX') / scale + centerX,
          y: rows[index] + t * (rows[index + 1] - rows[index])
        };
      }
    };
  }

  /* 控制点核对：按坐标契约把 CAD 点换算成世界点，与实测/控制点比较。
   * 没有控制点时状态是 unverified，不能当成"全部通过"。 */
  function controlPointReport(pairs, options) {
    const settings = options || {};
    if (!settings.crs) throw new Error('controlPointReport 需要坐标契约 crs，否则偏差恒为 0');
    const crs = settings.crs.cadScale ? settings.crs : createCrs(settings.crs);
    const tolerance = settings.tolerance === undefined ? DEFAULT_TOLERANCE : number(settings.tolerance, 'tolerance');
    if (!(tolerance > 0)) throw new Error('tolerance 必须大于 0');
    const items = (pairs || []).map((pair, index) => {
      if (!pair || !pair.cad || !pair.world) throw new Error(`控制点 ${index} 需要 cad 与 world 两个坐标`);
      const expected = cadToWorld(pair.cad, crs);
      const actual = point(pair.world, `pairs[${index}].world`);
      const deviation = Math.hypot(expected.x - actual.x, expected.y - actual.y, expected.z - actual.z);
      return { label: pair.label || `P${index + 1}`, deviation, expected, actual };
    });
    const max = items.reduce((value, item) => Math.max(value, item.deviation), 0);
    return {
      contract: CONTRACT_VERSION,
      tolerance,
      checked: items.length,
      maxDeviation: max,
      // 没有控制点就不能声称"已核对"，与"全部通过"区分开。
      status: items.length === 0 ? 'unverified' : max <= tolerance ? 'pass' : 'fail',
      items
    };
  }

  return {
    CONTRACT_VERSION,
    DEFAULT_TOLERANCE,
    createCrs,
    cadToWorld,
    worldToCad,
    rotateXZ,
    yawQuaternion,
    createLegacyPlanProjection,
    controlPointReport
  };
});
