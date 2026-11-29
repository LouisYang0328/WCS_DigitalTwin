/* 工业设备模板适配层：把现有 three.js 工厂包装成统一契约。
 *
 * 统一契约 = { template, group, metadata, updateLOD?, dispose() }：
 *   - 模板版本在注册表里固定，场景文档只引用 templateId + version；
 *     版本不匹配直接拒绝，避免"记了版本号却运行最新代码"。
 *   - 局部原点在模板里声明：bottom-center 表示底面中心即落地点；
 *     datum-left 表示左端行程零点（堆垛机轨道起点），两者不能混用。
 *   - 所有几何/材质释放都走 dispose，供草稿预览反复切换而不泄漏显存。
 */
(function (root, factory) {
  const api = factory();
  root.WcsEquipmentFactories = api;
  if (typeof module === 'object' && module.exports) module.exports = api;
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  const ENGINE = Object.freeze({ name: 'three', revision: '149', compatible: ['r149'] });

  // 模板注册表：新增设备类型在这里登记，场景文档即可引用；版本号随几何变化递增。
  // 参数边界/端口/机构节点必须与 templates/{code}/equipment-templates.json 一致，
  // 由 tests/validate-templates.cjs 双向校验，避免"文档写了限制、运行时不检查"。
  const TEMPLATES = Object.freeze({
    conveyor: Object.freeze({
      id: 'conveyor', version: '1.0.0', kind: 'conveyor', origin: 'bottom-center', api: 'WcsConveyorModel',
      params: {
        surfaceHeight: { type: 'number', min: 0.25, max: 2, default: 0.56, required: true },
        segment: { type: 'string', enum: ['branch', 'junction', 'trunk', 'header'], default: 'branch', required: true },
        width: { type: 'number', min: 0.15, max: 4, required: false }
      },
      ports: [
        { id: 'in', direction: 'in', position: [-0.5, 0.56, 0] },
        { id: 'out', direction: 'out', position: [0.5, 0.56, 0] }
      ],
      dynamicNodes: [{ name: 'belt', axis: 'x', range: [0, 1] }],
      selection: { node: 'segment-outline', highlight: 'emissive' }
    }),
    rack: Object.freeze({
      id: 'rack', version: '1.0.0', kind: 'rack', origin: 'bottom-center', api: 'WcsRackModel',
      params: {
        aisles: { type: 'integer', min: 1, max: 16, required: true },
        bays: { type: 'integer', min: 1, max: 200, required: true },
        levels: { type: 'integer', min: 1, max: 30, required: true },
        bayW: { type: 'number', min: 0.6, max: 4, default: 2, required: false },
        levelH: { type: 'number', min: 0.5, max: 4, default: 2, required: false },
        rackD: { type: 'number', min: 0.4, max: 2.5, default: 1.15, required: false },
        aisleW: { type: 'number', min: 1, max: 5, default: 1.9, required: false },
        pitch: { type: 'number', min: 1.5, max: 12, default: 6.5, required: false }
      },
      ports: [],
      dynamicNodes: [],
      selection: { node: 'rack-section', highlight: 'outline' }
    }),
    crane: Object.freeze({
      id: 'crane', version: '1.0.0', kind: 'crane', origin: 'datum-left', api: 'WcsCraneModel',
      params: {
        height: { type: 'number', min: 4, max: 45, required: true },
        length: { type: 'number', min: 4, max: 200, required: true },
        aisleWidth: { type: 'number', min: 1.7, max: 5, default: 1.9, required: false },
        spansFloors: { type: 'array', required: false },
        calibrationId: { type: 'string', maxLength: 64, required: false }
      },
      ports: [],
      dynamicNodes: [
        { name: 'travel', axis: 'x', range: [0, 40], calibrationId: 'cal-travel' },
        { name: 'lift', axis: 'y', range: [0.7, 19.3], calibrationId: 'cal-lift' },
        { name: 'fork', axis: 'z', range: [-1.2, 1.2], calibrationId: 'cal-fork' }
      ],
      selection: { node: 'crane-hit', highlight: 'outline' }
    }),
    placeholder: Object.freeze({
      id: 'placeholder', version: '1.0.0', kind: 'placeholder', origin: 'bottom-center', api: null,
      params: {}, ports: [], dynamicNodes: [], selection: { node: 'placeholder', highlight: 'none' }
    })
  });

  /* 参数校验：返回问题清单而不是抛错——加载器要把问题挂在场景告警里，
   * 而不是让整份文档因为一个越界参数完全打不开。 */
  function validateParams(template, params) {
    const schema = (template && template.params) || {};
    const values = params || {};
    const issues = [];
    for (const [name, rule] of Object.entries(schema)) {
      const value = values[name];
      if (value === undefined || value === null || value === '') {
        if (rule.required) issues.push({ code: 'TEMPLATE_PARAM_MISSING', param: name, templateId: template.id });
        continue;
      }
      if (rule.type === 'number' || rule.type === 'integer') {
        const number = Number(value);
        if (!Number.isFinite(number)) {
          issues.push({ code: 'TEMPLATE_PARAM_TYPE', param: name, templateId: template.id });
          continue;
        }
        if (rule.type === 'integer' && !Number.isInteger(number))
          issues.push({ code: 'TEMPLATE_PARAM_TYPE', param: name, templateId: template.id });
        if (rule.min !== undefined && number < rule.min)
          issues.push({ code: 'TEMPLATE_PARAM_RANGE', param: name, templateId: template.id, min: rule.min, value: number });
        if (rule.max !== undefined && number > rule.max)
          issues.push({ code: 'TEMPLATE_PARAM_RANGE', param: name, templateId: template.id, max: rule.max, value: number });
      } else if (rule.type === 'string') {
        if (typeof value !== 'string') issues.push({ code: 'TEMPLATE_PARAM_TYPE', param: name, templateId: template.id });
        if (rule.maxLength && String(value).length > rule.maxLength)
          issues.push({ code: 'TEMPLATE_PARAM_RANGE', param: name, templateId: template.id, maxLength: rule.maxLength });
        if (rule.enum && !rule.enum.includes(value))
          issues.push({ code: 'TEMPLATE_PARAM_ENUM', param: name, templateId: template.id, allowed: rule.enum });
      } else if (rule.type === 'array' && !Array.isArray(value)) {
        issues.push({ code: 'TEMPLATE_PARAM_TYPE', param: name, templateId: template.id });
      }
    }
    return issues;
  }

  function templateError(code, message) {
    const error = new Error(message);
    error.code = code;
    return error;
  }

  function resolveTemplate(templateId, version, kind) {
    const template = TEMPLATES[templateId];
    if (!template) throw templateError('TEMPLATE_UNKNOWN', `未登记的模板 ${templateId}；可用：${Object.keys(TEMPLATES).join('、')}`);
    if (version && version !== template.version)
      throw templateError('TEMPLATE_VERSION_MISMATCH',
        `模板 ${templateId} 版本不匹配：场景要求 ${version}，运行时为 ${template.version}`);
    if (kind && kind !== template.kind)
      throw templateError('TEMPLATE_KIND_MISMATCH', `模板 ${templateId} 的类型是 ${template.kind}，不能用于 ${kind}`);
    return template;
  }

  function create(options) {
    const settings = options || {};
    const THREE = settings.THREE;
    if (!THREE) throw new Error('设备适配层需要注入 THREE');
    const globals = settings.globals || {};
    const revision = String(THREE.REVISION === undefined ? '' : THREE.REVISION);
    const engineOk = ENGINE.revision === revision;

    function api(name) {
      const instance = globals[name];
      if (!instance) throw new Error(`设备工厂 ${name} 未加载（模板适配层无法创建几何）`);
      return instance;
    }

    function createConveyorSystem(params) {
      const model = api('WcsConveyorModel');
      const source = params || {};
      const system = model.createSystem({
        surfaceHeight: Number.isFinite(source.surfaceHeight) ? source.surfaceHeight : 0.56
      });
      return { template: TEMPLATES.conveyor, group: system.group, metadata: system.metadata, system };
    }

    // 一个输送段 = 一段独立几何；系统负责批量材质与运动，段本身只描述位置/尺寸/类型。
    function addConveyorSegment(system, object) {
      const params = object.params || {};
      const segment = system.addSegment({
        id: object.id,
        x: object.position.x,
        z: object.position.z,
        w: object.size.width,
        depth: object.size.length,
        kind: params.segment || 'branch',
        details: params.details !== false
      });
      return segment;
    }

    function createRackSection(params) {
      const model = api('WcsRackModel');
      const source = params || {};
      const aisles = Math.max(1, Math.round(source.aisles || 5));
      const bays = Math.max(1, Math.round(source.bays || 20));
      const levels = Math.max(1, Math.round(source.levels || 5));
      const bayW = source.bayW || 2;
      const levelH = source.levelH || 2;
      const rackD = source.rackD || 1.15;
      const aisleW = source.aisleW || 1.9;
      const pitch = source.pitch || 6.5;
      const cfg = { aisles, bays, levels, bayW, levelH, rackD, aisleW, pitch };
      const length = bays * bayW;
      const aisleZ = index => (index - (aisles - 1) / 2) * pitch;
      const section = model.createSection({
        cfg, length, height: levels * levelH, rowOffset: aisleW / 2 + rackD / 2, aisleZ,
        isUpper: source.isUpper === true
      });
      // 工厂的局部 x 从 0 起算；模板原点是底面中心，这里把几何移到 -LEN/2..LEN/2。
      section.group.position.x = -length / 2;
      const wrapper = new THREE.Group();
      wrapper.name = 'rack-section';
      wrapper.add(section.group);
      return { template: TEMPLATES.rack, group: wrapper, metadata: section.metadata, updateLOD: section.updateLOD, section };
    }

    function createCrane(params) {
      const model = api('WcsCraneModel');
      const source = params || {};
      const crane = model.create({
        height: source.height || 20,
        length: source.length || 40,
        aisleWidth: source.aisleWidth || 1.9,
        code: source.code || 'TC',
        makeLabel: source.makeLabel
      });
      return { template: TEMPLATES.crane, group: crane.group, metadata: crane.model ? undefined : undefined, model: crane };
    }

    /* 占位对象：未识别实体也要可见、可选、可补录，不能静默丢弃。 */
    function createPlaceholder(object) {
      const geometry = new THREE.BoxGeometry(object.size.width, object.size.height, object.size.length);
      const material = new THREE.MeshStandardMaterial({
        color: 0xd97706, transparent: true, opacity: 0.35, roughness: 0.6, metalness: 0
      });
      const mesh = new THREE.Mesh(geometry, material);
      mesh.position.y = object.size.height / 2;
      mesh.name = 'placeholder';
      const group = new THREE.Group();
      group.name = 'placeholder';
      group.add(mesh);
      return { template: TEMPLATES.placeholder, group, metadata: { placeholder: true } };
    }

    /* 递归释放几何、材质与贴图：草稿预览重载/切版本必须调用一次。 */
    function disposeGroup(group) {
      if (!group) return 0;
      let disposed = 0;
      group.traverse(node => {
        if (node.geometry) {
          node.geometry.dispose();
          disposed += 1;
        }
        const materials = Array.isArray(node.material) ? node.material : node.material ? [node.material] : [];
        for (const material of materials) {
          for (const key of ['map', 'normalMap', 'roughnessMap', 'metalnessMap', 'emissiveMap', 'alphaMap']) {
            if (material[key]) material[key].dispose();
          }
          material.dispose();
          disposed += 1;
        }
      });
      if (group.parent) group.parent.remove(group);
      return disposed;
    }

    return {
      engine: ENGINE,
      engineOk,
      templates: TEMPLATES,
      resolveTemplate,
      validateParams,
      createConveyorSystem,
      addConveyorSegment,
      createRackSection,
      createCrane,
      createPlaceholder,
      disposeGroup
    };
  }

  return { ENGINE, TEMPLATES, resolveTemplate, create };
});
