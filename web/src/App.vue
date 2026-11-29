<template>
  <div v-if="auth.status === 'loading'" class="session-loading"><span class="login-mark"></span><b>WCS 数字孪生</b><small>正在恢复安全会话…</small></div>
  <LoginView v-else-if="auth.status !== 'authenticated'" />
  <template v-else>
    <TopBar />
    <TwinView v-show="isTwin" />
    <!-- 顶栏是 position:absolute 的全局悬浮条(64px)，非三维路由内容必须从顶栏下缘排布，
         否则页首标题会被遮在顶栏下；workbench-view 同时充当滚动容器(body overflow:hidden)。 -->
    <div v-if="!isTwin" class="workbench-view"><router-view :key="route.name === 'modeling' ? project.code : undefined" /></div>
  </template>
</template>

<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, watch } from 'vue';
import { useRoute, useRouter } from 'vue-router';
import TopBar from './components/TopBar.vue';
import TwinView from './views/TwinView.vue';
import LoginView from './components/LoginView.vue';
import { loadEngine } from './engine/load-engine';
import { ensureModuleNavigation } from './engine/load-module-navigation';
import { auth, can, expireSession, loadSession } from './store/auth';
import { callEngine } from './store/twin';
import { loadDashboardConfig } from './store/dashboard';
import { loadCapabilities, loadProjects, project, projectCodeFromRoute, projectPath } from './store/project';

const route = useRoute();
const router = useRouter();
const isTwin = computed(() => route.meta?.twin === true);

let engineLoading = null;
const unauthorized = () => expireSession();

// 工程页深链：兼容旧路径 /devices、/simulator(服务端 301)与项目路径 /p/{code}/devices|simulator|integrations|admin|x/{定制页}。
const ENGINEERING_NEXT = /^\/(devices|simulator|integrations|admin|modeling)(\.html)?([?#].*)?$/;
const PROJECT_NEXT = /^\/p\/[a-z0-9][a-z0-9-]{0,31}(\/(devices|simulator|integrations|admin|modeling|x\/[A-Za-z0-9]{1,32}))?([?#].*)?$/;

/* 引擎只装载一次，且只在三维路由可见时装载；
 * 切去工程页时通过事件让渲染循环挂起，切回来再恢复。 */
async function ensureEngine() {
  if (engineLoading) return engineLoading;
  engineLoading = (async () => {
    // 看板配置暂不可用时，三维现场仍可独立启动；配置返回后由看板自身更新。
    loadDashboardConfig().catch(() => { /* 保留默认配置 */ });
    await nextTick();
    return loadEngine();
  })();
  return engineLoading;
}

// 三维草稿预览：建模工作台以 #preview=<version> 跳回三维现场，直接装配 SceneDocument，
// 不写库、不改运行场景数据；去掉 hash 即恢复运行视图。
let previewKey = '';
async function applyScenePreviewFromHash() {
  if (!isTwin.value || !(await engineLoading) || !isTwin.value) return;
  const match = /^#preview=([^&]+)/.exec(location.hash || '');
  if (!match) {
    if (previewKey) { callEngine('setScenePreview', false); previewKey = ''; }
    return;
  }
  let version;
  try { version = decodeURIComponent(match[1]); } catch (_) { return; }
  const sceneId = new URLSearchParams(location.search).get('scene') || 'default';
  const code = project.code;
  const key = JSON.stringify([code, sceneId, version]);
  if (key === previewKey) return;
  const url = `/api/projects/${encodeURIComponent(code)}/modeling/scenes/`
    + `${encodeURIComponent(version)}?sceneId=${encodeURIComponent(sceneId)}`;
  try {
    await callEngine('loadSceneDocument', url);
    callEngine('setScenePreview', true);
    previewKey = key;
  } catch (error) {
    console.error('[twin] 草稿预览加载失败', error);
  }
}

// 项目能力下发:功能点 × 权限 × 运行模式的交集,驱动导航与入口显隐;项目不存在回落默认项目。
async function syncCapabilities() {
  const code = projectCodeFromRoute(route);
  if (code === project.code && project.capabilities) return;
  const previousSceneKey = project.capabilities?.scene?.key;
  try {
    await loadCapabilities(code);
    // 场景资源(布局/映射)变化时引擎全局不可热换,整页重载到新项目落地页。
    const nextSceneKey = project.capabilities?.scene?.key;
    if (engineLoading && previousSceneKey && nextSceneKey && previousSceneKey !== nextSceneKey) {
      location.assign(projectPath(code));
      return;
    }
    // 看板按项目隔离:切换项目后重载看板配置;引擎未装载时静默,进入三维路由会再拉。
    if (engineLoading) {
      try { await loadDashboardConfig(); } catch (_) { /* 保留当前看板,接口错误由看板自身展示 */ }
    }
  } catch (_) {
    if (code !== 'default') router.replace('/');
  }
}

async function enterWorkspace() {
  if (auth.status !== 'authenticated') return;
  // 顶栏弹层交互在工程页同样需要（三维路由会由引擎装载顺带注入，脚本自带幂等守卫）。
  await nextTick();
  ensureModuleNavigation();
  loadProjects();
  // 登录回跳优先：工程页要求连接管理权限,项目路径按白名单透传 query/hash。
  const next = new URLSearchParams(location.search).get('next');
  if (next) {
    const target = next.replace('.html', '');
    const isEngineering = ENGINEERING_NEXT.test(next) || /\/(devices|simulator|integrations|admin)([?#].*)?$/.test(target);
    const allowed = ENGINEERING_NEXT.test(next) || PROJECT_NEXT.test(target);
    // 集成互联/项目管理回跳要求各自的管理权限,其余工程页要求连接管理权限。
    const permitted = /integrations/.test(target) ? can('manage:integrations')
      : /admin/.test(target) ? can('manage:projects')
      : /modeling/.test(target) ? can('model:import')
      : can('manage:connections');
    if (allowed && (!isEngineering || permitted)) {
      await router.push(target);
      await syncCapabilities();
      if (isTwin.value) await ensureEngine();
      return;
    }
  }
  await syncCapabilities();
  if (isTwin.value) {
    await ensureEngine();
    await applyScenePreviewFromHash();
  }
}

onMounted(async () => {
  window.addEventListener('wcs:unauthorized', unauthorized);
  window.addEventListener('hashchange', applyScenePreviewFromHash);
  await loadSession();
  await enterWorkspace();
});
onBeforeUnmount(() => {
  window.removeEventListener('wcs:unauthorized', unauthorized);
  window.removeEventListener('hashchange', applyScenePreviewFromHash);
});

// 登录组件只负责写入会话；状态变为已认证后再初始化工作区，避免匿名请求设备数据。
watch(() => auth.status, status => { if (status === 'authenticated') enterWorkspace(); });

// 路由显隐 ↔ 引擎挂起/恢复；带着 hash 深链（#f=1、#dash=1）进来时同步给引擎。
watch(isTwin, async twin => {
  if (auth.status !== 'authenticated') return;
  if (twin) {
    await nextTick();
    if (!await ensureEngine() || !isTwin.value) return;
    window.dispatchEvent(new CustomEvent('wcs:twin-route-hidden', { detail: { visible: true } }));
    await applyScenePreviewFromHash();
    if (location.hash) window.dispatchEvent(new Event('hashchange'));
  } else {
    window.dispatchEvent(new CustomEvent('wcs:twin-route-hidden', { detail: { visible: false } }));
  }
});

// 项目切换(路由 code 变化)→ 重新拉取能力集;项目不存在由 syncCapabilities 回落默认项目。
watch(() => route.params.code, () => {
  if (auth.status !== 'authenticated') return;
  syncCapabilities();
});
</script>
