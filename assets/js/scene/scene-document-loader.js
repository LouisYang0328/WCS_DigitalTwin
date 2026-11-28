/* SceneDocument → three.js 场景装配器（P1 适配器 PoC）。
 *
 * 只做"数据到几何"的确定性装配：不做业务校验（服务端已校验），但会对模板版本、
 * 未知类型和重复 ID 做防御性处理——未知类型渲染成橙色占位并记入 warnings，
 * 不能静默丢弃，否则工程师会以为图纸里没有这个设备。
 *
 * 生命周期：load() 产出一个独立 Group，卸载时 dispose() 递归释放几何/材质/贴图。
 * 装配器不拥有渲染器、相机和动画循环，便于在同一画布里切换"运行视图 / 草稿预览"。
 */
(function (root, factory) {
  const api = factory();
  root.WcsSceneDocumentLoader = api;
  if (typeof module === 'object' && module.exports) module.exports = api;
})(typeof globalThis !== 'undefined' ? globalThis : this, function () {
  'use strict';

  const SUPPORTED_SCHEMA = 1;

  function create(options) {
    const settings = options || {};
    const THREE = settings.THREE;
    if (!THREE) throw new Error('场景装配器需要注入 THREE');
    const factories = settings.factories;
    if (!factories) throw new Error('场景装配器需要注入设备模板适配层 factories');

    function load(input, loadOptions) {
      const document = typeof input === 'string' ? JSON.parse(input) : input;
      const warnings = [];
      if (!document || typeof document !== 'object') throw new Error('场景文档必须是对象');
      if (document.schemaVersion !== SUPPORTED_SCHEMA)
        throw new Error(`不支持的场景文档 schemaVersion ${document.schemaVersion}；当前适配器支持 ${SUPPORTED_SCHEMA}`);
      if (!Array.isArray(document.objects)) throw new Error('场景文档缺少 objects 数组');
      if (!factories.engineOk)
        warnings.push(`引擎版本 ${THREE.REVISION} 与模板声明版本 ${factories.engine.revision} 不一致，几何效果可能不同`);

      const rootGroup = new THREE.Group();
      rootGroup.name = `SceneDocument:${document.sceneId || 'unknown'}@${document.version || '0'}`;
      // 宿主场景（或预览容器）由调用方提供：装配器不拥有场景，只产出一棵可整体卸载的子树。
      if (loadOptions && loadOptions.parent) loadOptions.parent.add(rootGroup);
      const floors = new Map((document.floors || []).map(floor => [String(floor.level), floor]));
      const entries = new Map();
      const conveyorSystems = new Map();
      const byKind = {};

      for (const object of document.objects) {
        if (!object || !object.id) {
          warnings.push('对象缺少稳定 ID，已跳过');
          continue;
        }
        if (entries.has(object.id)) {
          warnings.push(`对象 ID 重复，只保留第一个：${object.id}`);
          continue;
        }
        const floor = floors.get(String(object.floor));
        let instance;
        let holder = null;
        try {
          // 模板版本必须逐项核对：场景记了 1.0.0 就不能运行 1.1.0 的几何。
          const template = factories.resolveTemplate(object.templateId, object.templateVersion, object.kind);
          const paramsForValidation = object.kind === 'crane'
            ? { ...object.params, height: object.size.height, length: object.size.length }
            : object.params;
          for (const issue of factories.validateParams(template, paramsForValidation)) {
            warnings.push(`${object.id}：模板参数${issue.code === 'TEMPLATE_PARAM_RANGE' ? '越界' : '不合规'}（${issue.param}）`);
          }
          if (object.kind === 'conveyor') {
            // 输送段共享楼层系统的批量几何，自身只有轮廓拾取体，不能另建容器 Group。
            instance = addConveyor(object, floor, conveyorSystems);
          } else {
            if (object.kind === 'rack')
              instance = factories.createRackSection({ ...object.params, isUpper: Number(object.floor) > 1 });
            else if (object.kind === 'crane')
              instance = factories.createCrane({
                ...object.params, height: object.size.height, length: object.size.length,
                code: object.source && object.source.drawingNo
              });
            else if (object.kind === 'placeholder') instance = factories.createPlaceholder(object);
            else throw new Error(`适配器暂不支持类型 ${object.kind}`);
            holder = new THREE.Group();
            holder.name = object.id;
            holder.userData.sceneObject = identityOf(object);
            holder.position.set(object.position.x, object.position.y, object.position.z);
            if (object.yawDeg) holder.rotation.y = object.yawDeg * Math.PI / 180;
            holder.add(instance.group);
            rootGroup.add(holder);
          }
        } catch (error) {
          warnings.push(`${object.id}：${error.message}，已用占位几何代替`);
          instance = factories.createPlaceholder(object);
          holder = new THREE.Group();
          holder.name = object.id;
          holder.userData.sceneObject = identityOf(object);
          holder.position.set(object.position.x, object.position.y, object.position.z);
          holder.add(instance.group);
          rootGroup.add(holder);
        }

        entries.set(object.id, {
          id: object.id,
          kind: object.kind,
          floor: object.floor,
          templateId: object.templateId,
          templateVersion: object.templateVersion,
          object,
          instance,
          holder,
          anchor: holder || (instance.segment && instance.segment.selection) || instance.group,
          isPlaceholder: instance.template.id === 'placeholder'
        });
        byKind[object.kind] = (byKind[object.kind] || 0) + 1;
      }

      // 批处理收口：输送系统在 finish() 时才把累积的变换合成 InstancedMesh，
      // 不调用会只剩选中轮廓而没有可渲染几何（浏览器里表现为"看不见"）。
      for (const entry of conveyorSystems.values()) {
        if (entry.system && typeof entry.system.finish === 'function') entry.system.finish();
      }

      let highlighted = null;
      let helper = null;

      function clearHighlight() {
        if (highlighted && typeof highlighted.instance.setSelected === 'function') highlighted.instance.setSelected(false);
        highlighted = null;
        if (helper) {
          if (helper.parent) helper.parent.remove(helper);
          if (helper.geometry) helper.geometry.dispose();
          helper = null;
        }
      }

      function select(id) {
        const entry = entries.get(id);
        if (!entry) return null;
        clearHighlight();
        highlighted = entry;
        if (typeof entry.instance.setSelected === 'function') entry.instance.setSelected(true);
        else if (typeof THREE.BoxHelper === 'function' && entry.anchor) {
          helper = new THREE.BoxHelper(entry.anchor, 0xffc247);
          helper.name = 'selection-highlight';
          rootGroup.add(helper);
        }
        return {
          id: entry.id, kind: entry.kind, floor: entry.floor,
          templateId: entry.templateId, templateVersion: entry.templateVersion,
          position: { x: entry.object.position.x, y: entry.object.position.y, z: entry.object.position.z }
        };
      }

      function dispose() {
        clearHighlight();
        const disposed = factories.disposeGroup(rootGroup);
        if (loadOptions && loadOptions.parent) loadOptions.parent.remove(rootGroup);
        entries.clear();
        conveyorSystems.clear();
        return disposed;
      }

      return {
        group: rootGroup,
        entries,
        select,
        dispose,
        summary: {
          schemaVersion: document.schemaVersion,
          projectCode: document.projectCode,
          sceneId: document.sceneId,
          version: document.version,
          objects: entries.size,
          byKind,
          placeholders: [...entries.values()].filter(entry => entry.isPlaceholder).length,
          warnings: [...(document.warnings || []), ...warnings]
        }
      };

      /* 输送线按楼层共享一个系统（批量材质与运动），段几何按对象逐个添加。 */
      function addConveyor(object, floor, systems) {
        const key = String(object.floor);
        let entry = systems.get(key);
        if (!entry) {
          entry = factories.createConveyorSystem(object.params);
          // 系统内部只处理 surfaceHeight 以上的几何，楼层标高由宿主 Group 承担。
          entry.group.position.y = floor ? Number(floor.elevation) || 0 : 0;
          entry.group.name = `conveyor-system:${key}`;
          rootGroup.add(entry.group);
          systems.set(key, entry);
        }
        const segment = factories.addConveyorSegment(entry.system, object);
        return {
          template: factories.templates.conveyor,
          group: segment.selection,
          metadata: segment.metadata,
          segment,
          setSelected: segment.setSelected,
          setAlarm: segment.setAlarm
        };
      }

      function identityOf(object) {
        return {
          id: object.id, kind: object.kind, floor: object.floor,
          templateId: object.templateId, templateVersion: object.templateVersion
        };
      }
    }

    return { load };
  }

  return { SUPPORTED_SCHEMA, create };
});
