/* 三维引擎按顺序装载：先让 Vue 壳与加载层上屏，再解析 1.6MB 脚本，
 * 避免首屏被同步脚本解析阻塞成白屏。echarts 由 twin-scene.js 在打开看板时按需加载。
 * 场景布局与 S7 映射按项目解析(capabilities.scene):项目覆盖 → 模板 → 平台内置。 */
import { ref } from 'vue';
import { project } from '../store/project';
import { twin } from '../store/twin';
import { createEngineLoader } from './script-loader.js';

const PLATFORM_LAYOUT = '/assets/conveyor-layout.js';
const PLATFORM_MAPPING = '/assets/conveyor-s7-mapping.js';

function sceneScripts() {
  const scene = project.capabilities?.scene;
  return [scene?.layoutUrl || PLATFORM_LAYOUT, scene?.mappingUrl || PLATFORM_MAPPING];
}

function engineScripts() {
  return [
    '/assets/three.min.js',
    ...sceneScripts(),
    '/assets/js/equipment/rack-model.js',
    '/assets/js/equipment/crane-model.js',
    '/assets/js/equipment/inventory-model.js',
    '/assets/js/equipment/conveyor-model.js',
    '/assets/js/equipment/conveyor-load.js',
    '/assets/js/equipment/pallet-magazine.js',
    '/assets/js/equipment/warehouse-lighting.js',
    '/assets/js/equipment/warehouse-environment.js',
    '/assets/js/scene/coordinates.js',
    '/assets/js/scene/object-identity.js',
    '/assets/js/scene/equipment-factories.js',
    '/assets/js/scene/scene-document-loader.js',
    '/assets/vendor/three-postfx.min.js',
    '/assets/js/rendering/postprocessing.js',
    '/assets/js/api-client.js',
    '/assets/js/twin-scene.js',
    '/assets/js/module-navigation.js'
  ];
}

export const engineLoadError = ref('');

function injectScript(src) {
  return new Promise((resolve, reject) => {
    const script = document.createElement('script');
    script.src = src;
    script.async = false;
    script.onload = resolve;
    script.onerror = () => {
      script.remove();
      reject(new Error('模块加载失败: ' + src));
    };
    document.head.appendChild(script);
  });
}

const start = createEngineLoader({
  // 两帧后开始，确保 Vue 的舞台和加载层已上屏。
  afterPaint: () => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))),
  scripts: engineScripts,
  inject: injectScript,
  ready: () => twin.engine.ready
});

export async function loadEngine() {
  try {
    await start();
    return true;
  } catch (error) {
    engineLoadError.value = '三维现场加载失败，请刷新页面重试。';
    console.error('[twin]', error);
    return false;
  }
}
