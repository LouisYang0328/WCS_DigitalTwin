/* 稳定对象身份规则（前端/工具/Worker 共用）。
 *
 * 身份 = 项目 : 楼层 : 类型 : 来源编号，例如 default:1:conveyor:1028。
 * 来源编号取图纸上的设备编号，是唯一跨版本稳定的锚点；CAD handle、文字位置和坐标
 * 只能作为匹配证据，不能单独决定身份（重画图纸后 handle 会变）。
 *
 * 跨层设备（堆垛机、跨层提升机）楼层位写 *，并只允许存在一个实例：
 * 它在 1F/2F 都可见，但运行设备只有一个，避免同一机构被两份遥测驱动。
 */
(function (root, factory) {
  const api = factory();
  root.WcsObjectIdentity = api;
  if (typeof module === 'object' && module.exports) module.exports = api;
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  const ANY_FLOOR = '*';
  const KINDS = Object.freeze(['conveyor', 'rack', 'crane', 'wall', 'column', 'placeholder']);
  const PROJECT = /^[a-z0-9][a-z0-9-]{1,31}$/;
  const FLOOR = /^(\*|-?\d{1,3})$/;
  const SOURCE = /^[A-Z0-9][A-Z0-9._-]{0,31}$/;

  function normalizeSource(raw) {
    const text = String(raw === undefined || raw === null ? '' : raw).trim().replace(/\s+/g, '-').toUpperCase();
    if (!SOURCE.test(text))
      throw new Error(`来源编号不合法：${raw}（允许字母、数字、. _ -，最长 32 位，且以字母或数字开头）`);
    return text;
  }

  function build(input) {
    const source = input || {};
    const project = String(source.project || '').trim().toLowerCase();
    if (!PROJECT.test(project)) throw new Error(`项目编码不合法：${source.project}`);
    const kind = String(source.kind || '').trim().toLowerCase();
    if (!KINDS.includes(kind)) throw new Error(`对象类型不合法：${source.kind}（可用：${KINDS.join('、')}）`);
    const floor = source.floor === ANY_FLOOR ? ANY_FLOOR : String(Number(source.floor));
    if (!FLOOR.test(floor)) throw new Error(`楼层不合法：${source.floor}`);
    return `${project}:${floor}:${kind}:${normalizeSource(source.source)}`;
  }

  function parse(id) {
    const parts = String(id || '').split(':');
    if (parts.length !== 4) return null;
    const [project, floor, kind, source] = parts;
    if (!PROJECT.test(project) || !FLOOR.test(floor) || !KINDS.includes(kind) || !SOURCE.test(source)) return null;
    return { project, floor: floor === ANY_FLOOR ? ANY_FLOOR : Number(floor), kind, source, crossFloor: floor === ANY_FLOOR };
  }

  function assertStable(id) {
    const parsed = parse(id);
    if (!parsed) throw new Error(`对象 ID 不符合稳定身份规则：${id}`);
    return parsed;
  }

  /* 堆垛机等跨层机构：身份与楼层无关，运行实例只有一个。 */
  const crossFloorId = (project, kind, source) => build({ project, kind, floor: ANY_FLOOR, source });

  /* 旧布局里的设备编号没有楼层前缀：迁移时补成规则 ID，保持原编号可追溯。 */
  const fromLegacy = (project, floor, kind, drawingNo) => build({ project, floor, kind, source: drawingNo });

  /* 稳定性检查：同一场景内 ID 不得重复；跨层设备不得按楼层重复出现。
   * 返回 {ok, duplicates, crossFloorRepeats}，由调用方决定阻断还是告警。 */
  function audit(objects) {
    const seen = new Map();
    const duplicates = [];
    for (const object of objects || []) {
      const id = object && object.id;
      if (!id) { duplicates.push({ id: '', reason: 'missing-id' }); continue; }
      if (seen.has(id)) duplicates.push({ id, reason: 'duplicate' });
      else seen.set(id, object);
    }
    const crossFloor = new Map();
    for (const object of objects || []) {
      if (!object || object.floor !== ANY_FLOOR) continue;
      // 场景对象的 source 是 {drawingNo,...}；也接受旧代码直接给字符串。
      const source = object.source && typeof object.source === 'object' ? object.source.drawingNo : object.source;
      const key = `${object.kind}:${source}`;
      crossFloor.set(key, (crossFloor.get(key) || 0) + 1);
    }
    const crossFloorRepeats = [...crossFloor.entries()]
      .filter(([, count]) => count > 1)
      .map(([key]) => key);
    return { ok: duplicates.length === 0 && crossFloorRepeats.length === 0, duplicates, crossFloorRepeats };
  }

  return { ANY_FLOOR, KINDS, normalizeSource, build, parse, assertStable, crossFloorId, fromLegacy, audit };
});
