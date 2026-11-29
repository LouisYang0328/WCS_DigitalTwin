<template>
  <header ref="topbar" class="topbar app-topbar" :class="{ 'is-collapsed': collapsed, 'is-menu-open': menuOpen }">
    <router-link class="brand" :title="[projectTitle, projectSubtitle].filter(Boolean).join(' · ')" :to="{ path: projectPath(project.code) }">
      <span class="mark"></span>
      <span class="workspace-brand-title">{{ projectTitle }}</span>
      <span class="brand-context">三维现场</span>
    </router-link>
    <div id="workspaceNavigation" ref="navigation" class="workspace-navigation" @click="handleNavigationClick">
      <div class="workspace-menu-head">
        <h2>功能菜单</h2>
        <button v-if="manuallyCollapsed && !automaticallyCollapsed" type="button" class="module-button" @click="pinNavigation">
          展开到顶栏
        </button>
      </div>
      <div v-if="project.list.length > 1" class="workspace-project">
        <label for="workspaceProject">项目</label>
        <select id="workspaceProject" class="project-switch" aria-label="切换项目" :value="project.code" @change="switchProject">
          <option v-for="item in project.list" :key="item.code" :value="item.code">{{ item.name }}</option>
        </select>
      </div>

      <!-- 全站唯一导航源：三维路由显示引擎绑定的楼层/视角控件，
           工程路由显示深链入口；引擎元素始终挂载（v-show），避免引擎缓存的引用失效。 -->
      <nav class="module-nav" aria-label="功能模块" @toggle.capture="alignOpenPopover">
        <details class="nav-module" data-module="display">
          <summary class="module-button" :class="{ active: isTwin }" id="displayModuleSummary" aria-controls="displayModulePanel">
            <svg viewBox="0 0 24 24" aria-hidden="true"><path d="m12 3 9 5-9 5-9-5 9-5ZM3 12l9 5 9-5M3 16l9 5 9-5"/></svg>
            <span>页面展示</span><small v-show="isTwin" data-display-label>双层 · 总览</small><i class="module-caret" aria-hidden="true"></i>
          </summary>
          <div class="module-popover display-popover" id="displayModulePanel">
            <div v-show="isTwin">
              <div class="module-section">
                <h3>楼层展示</h3>
                <div class="seg" id="floorTabs" role="group" aria-label="楼层展示">
                  <!-- 楼层按钮由项目建模(capabilities.model.floors)驱动;引擎目前固定两层,
                       层数不是 2 时保留内置兜底,避免出现引擎渲染不出来的楼层。 -->
                  <template v-if="floorTabs">
                    <button v-for="tab in floorTabs" :key="tab.mode" type="button" :data-mode="tab.mode" data-close-module
                      :class="{ on: tab.mode === 3 }" :title="tab.title">{{ tab.label }}</button>
                  </template>
                  <template v-else>
                    <button type="button" data-mode="1" data-close-module>一层</button>
                    <button type="button" data-mode="2" data-close-module>二层</button>
                    <button type="button" class="on" data-mode="3" data-close-module title="1F 在下、2F 在上，同一平面位置上下叠放">双层</button>
                  </template>
                </div>
              </div>
              <div class="module-section">
                <h3>观察视角</h3>
                <div class="seg" id="viewBtns" role="group" aria-label="观察视角">
                  <button type="button" class="on" data-view="overview" data-close-module>总览</button>
                  <button type="button" data-view="top" data-close-module>俯视</button>
                  <button type="button" data-view="aisle" data-close-module>巷道</button>
                  <button type="button" data-view="walk" data-close-module>现场</button>
                  <button type="button" data-view="fpv" data-close-module title="点地面选择站立位置，进入第一视角">第一视角</button>
                </div>
              </div>
              <div class="module-section module-display-options">
                <button class="immersive-btn" id="btnImmersive" type="button" aria-pressed="false" title="收起侧栏，放大三维场景">沉浸视图</button>
              </div>
            </div>
            <div v-if="!isTwin">
              <a class="module-option" href="#f=1" @click.prevent="goTwin('#f=1')"><strong>一层</strong><small>查看一层现场</small><span aria-hidden="true">→</span></a>
              <a class="module-option" href="#f=2" @click.prevent="goTwin('#f=2')"><strong>二层</strong><small>查看二层现场</small><span aria-hidden="true">→</span></a>
              <a class="module-option" href="#f=both" @click.prevent="goTwin('#f=both')"><strong>双层</strong><small>同时查看两层现场</small><span aria-hidden="true">→</span></a>
            </div>
          </div>
        </details>

        <!-- 业务模块来自 capabilities.nav(页面集合 × 导航注册表):权限/功能点/运行模式已在服务端过滤,
             新增页面或调整分组不再改这里,避免两处清单漂移。 -->
        <details v-for="group in navGroups" :key="group.key" class="nav-module" :data-module="group.key">
          <summary class="module-button" :class="{ active: group.active }" :title="group.label" :aria-controls="`${group.key}ModulePanel`">
            <svg viewBox="0 0 24 24" aria-hidden="true"><path :d="navIcon(group.icon)"/></svg>
            <span>{{ group.label }}</span>
            <small v-if="group.activeLabel">{{ group.activeLabel }}</small>
            <i class="module-caret" aria-hidden="true"></i>
          </summary>
          <div class="module-popover connection-popover" :id="`${group.key}ModulePanel`">
            <router-link v-for="item in group.items" :key="item.key" class="module-option" :to="{ path: item.path }"
              :aria-current="item.active ? 'page' : undefined">
              <strong>{{ item.title }}</strong><small>{{ item.description }}</small>
              <span aria-hidden="true">{{ item.active ? '✓' : '→' }}</span>
            </router-link>
          </div>
        </details>

        <button
          v-if="hasFeature('dashboard')"
          class="module-button dash-btn"
          id="btnDash"
          type="button"
          title="打开任务 / 库位 / 报警数据看板"
          aria-controls="dash"
          :aria-expanded="dash.open ? 'true' : 'false'"
          @click="openDash"
        >
          <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 19V10M9.5 19V5M15 19v-6M20 19V8"/></svg>
          <span>数据看板</span>
        </button>
      </nav>

      <div class="workspace-status">
        <div class="live" v-show="isTwin"><i></i><span id="linkText">WCS 数据链路 · 模拟</span></div>
        <div class="clock" id="clock">00:00:00</div>
      </div>
      <div class="account-area">
        <div class="account-identity" :title="roleLabels[auth.user?.role]">
          <span>{{ auth.user?.displayName || auth.user?.username }}</span><small>{{ roleLabels[auth.user?.role] }}</small>
        </div>
        <button v-if="can('manage:users')" class="account-manage" type="button" @click="openUsers">用户管理</button>
        <button class="account-logout" type="button" title="退出登录" @click="signOut">退出</button>
      </div>
    </div>
    <button id="workspaceMenuToggle" ref="menuToggle" class="module-button workspace-menu-toggle" type="button"
      aria-controls="workspaceNavigation" :aria-expanded="!collapsed || menuOpen"
      :aria-label="menuOpen ? '收起功能菜单' : collapsed ? '展开功能菜单' : '收起顶部导航'"
      @click="toggleMenu">
      <svg viewBox="0 0 24 24" aria-hidden="true"><path :d="menuOpen ? 'm6 6 12 12M6 18 18 6' : NAV_ICONS.default" /></svg>
      <span>{{ collapsed ? '功能菜单' : '收起导航' }}</span>
    </button>
  </header>
  <UserManagement :open="usersOpen" @close="closeUsers" />
</template>

<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { useRoute, useRouter } from 'vue-router';
import { callEngine, twin } from '../store/twin';
import { auth, can, logout, roleLabels } from '../store/auth';
import { hasFeature, project, projectPath } from '../store/project';
import UserManagement from './UserManagement.vue';

const route = useRoute();
const router = useRouter();
const isTwin = computed(() => route.meta?.twin === true);
const topbar = ref(null);
const navigation = ref(null);
const menuToggle = ref(null);
const automaticallyCollapsed = ref(true);
const manuallyCollapsed = ref(false);
const menuOpen = ref(false);
const collapsed = computed(() => automaticallyCollapsed.value || manuallyCollapsed.value);

// 模块图标是纯展示资源,由服务端给图标键、这里映射路径;未知键回退通用图标。
const NAV_ICONS = {
  connection: 'M8 3v5m8-5v5M6 8h12v3a6 6 0 0 1-6 6v4M6 11H3m18 0h-3',
  database: 'M4 6c0-1.7 3.6-3 8-3s8 1.3 8 3-3.6 3-8 3-8-1.3-8-3Zm0 0v6c0 1.7 3.6 3 8 3s8-1.3 8-3V6M4 12v6c0 1.7 3.6 3 8 3s8-1.3 8-3v-6',
  layers: 'M12 3 3 8l9 5 9-5-9-5ZM5 10v4l7 4 7-4v-4M5 15v4l7 4 7-4v-4',
  pages: 'M4 5h16v4H4zM4 12h7v7H4zM14 12h6v7h-6z',
  model: 'M12 3 3 8v8l9 5 9-5V8l-9-5Zm0 5.2 5.4-3M12 8.2 6.6 5.2M12 8.2V21',
  default: 'M4 6h16M4 12h16M4 18h16'
};
const navIcon = key => NAV_ICONS[key] || NAV_ICONS.default;

// 激活态按当前路由路径与导航项 path 精确匹配;分组摘要显示命中页面的短标签。
const navGroups = computed(() => (project.capabilities?.nav || []).map(group => {
  const items = (group.items || []).map(item => ({ ...item, active: route.path === item.path }));
  const active = items.find(item => item.active);
  return { ...group, items, active: Boolean(active), activeLabel: active?.short || '' };
}));

// 楼层标签来自项目建模:建模恰好是 1F/2F 两层时直接映射到引擎既有 mode(1/2/3),
// 改层名即生效;层数或层号不匹配(引擎暂只支持两层)时回退内置按钮,避免给出无效楼层。
const floorTabs = computed(() => {
  const floors = project.capabilities?.model?.floors;
  if (!Array.isArray(floors) || floors.length !== 2) return null;
  if (Number(floors[0]?.level) !== 1 || Number(floors[1]?.level) !== 2) return null;
  return [
    { mode: 1, label: floors[0]?.name || '一层' },
    { mode: 2, label: floors[1]?.name || '二层' },
    { mode: 3, label: '双层', title: '引擎按上下两层叠放展示' }
  ];
});

// 项目标题/副标题可由项目主题(theme)定制;未配置时保持现有文案。
const projectTitle = computed(() =>
  project.capabilities?.theme?.title || project.capabilities?.name || 'WCS 数字孪生');
const projectSubtitle = computed(() =>
  project.capabilities?.theme?.subtitle || '1F / 2F · 5 巷道 · 共用 TC01–TC05');
const switchProject = event => {
  closeMenu(true);
  router.push(projectPath(event.target.value));
};

// 顶栏其余部分仍由三维引擎与 module-navigation.js 更新；看板入口在工程路由时先回三维再打开。
const dash = computed(() => twin.dash);
const usersOpen = ref(false);
const openDash = () => {
  closeMenu();
  if (isTwin.value) { callEngine('openDash'); return; }
  router.push({ path: projectPath(project.code), hash: '#dash=1' });
};
const goTwin = hash => router.push({ path: projectPath(project.code), hash });
const signOut = async () => { await logout(); location.reload(); };

function openUsers() {
  closeMenu();
  usersOpen.value = true;
  nextTick(() => document.querySelector('.users-modal .platform-icon-btn')?.focus());
}

function closeUsers() {
  usersOpen.value = false;
  nextTick(() => (collapsed.value ? menuToggle.value : navigation.value?.querySelector('.account-manage'))?.focus());
}

function closeModules() {
  for (const module of navigation.value?.querySelectorAll('details.nav-module[open]') || []) module.open = false;
}

function closeMenu(restoreFocus = false) {
  if (!menuOpen.value) return;
  menuOpen.value = false;
  closeModules();
  if (restoreFocus) nextTick(() => menuToggle.value?.focus({ preventScroll: true }));
}

function toggleMenu() {
  if (!collapsed.value) {
    manuallyCollapsed.value = true;
    closeModules();
  } else if (menuOpen.value) {
    closeMenu(true);
  } else {
    menuOpen.value = true;
    nextTick(() => {
      if (!menuOpen.value || !navigation.value) return;
      navigation.value.scrollTop = 0;
      navigation.value.querySelector('.workspace-project select, .module-nav summary')?.focus({ preventScroll: true });
    });
  }
}

function pinNavigation() {
  closeMenu();
  manuallyCollapsed.value = false;
  nextTick(() => menuToggle.value?.focus({ preventScroll: true }));
}

function handleNavigationClick(event) {
  if (event.target instanceof Element && event.target.closest('a.module-option, [data-close-module], #btnImmersive')) closeMenu(true);
}

function handleOutsidePointer(event) {
  if (!menuOpen.value || navigation.value?.contains(event.target) || menuToggle.value?.contains(event.target)) return;
  closeMenu();
}

function handleEscape(event) {
  if (!menuOpen.value || event.key !== 'Escape' || event.defaultPrevented) return;
  event.preventDefault();
  event.stopPropagation();
  const module = navigation.value?.querySelector('details.nav-module[open]');
  if (!module) {
    closeMenu(true);
    return;
  }
  module.open = false;
  module.querySelector('summary')?.focus({ preventScroll: true });
}

function alignOpenPopover() {
  if (collapsed.value) return;
  const popover = navigation.value?.querySelector('details.nav-module[open] > .module-popover');
  if (!popover) return;
  popover.style.removeProperty('--popover-shift');
  const { left, right } = popover.getBoundingClientRect();
  const shift = Math.max(12 - left, Math.min(0, document.documentElement.clientWidth - right - 12));
  popover.style.setProperty('--popover-shift', shift + 'px');
}

let resizeObserver;
let labelObserver;
let measurementFrame = 0;

function measureNavigation() {
  const header = topbar.value;
  const rail = navigation.value;
  if (!header || !rail || !menuToggle.value) return;
  header.dataset.measuring = '';
  const style = getComputedStyle(header);
  const available = header.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
  const required = header.querySelector('.brand').getBoundingClientRect().width + rail.getBoundingClientRect().width
    + menuToggle.value.getBoundingClientRect().width + 2 * parseFloat(style.columnGap);
  delete header.dataset.measuring;
  automaticallyCollapsed.value = header.clientWidth <= 900 || required > available + 0.5;
  alignOpenPopover();
}

function scheduleMeasurement() {
  if (measurementFrame) return;
  measurementFrame = requestAnimationFrame(() => {
    measurementFrame = 0;
    measureNavigation();
  });
}

watch([projectTitle, navGroups, () => project.list, () => auth.user, isTwin], scheduleMeasurement, { flush: 'post' });
watch(collapsed, compact => {
  const shouldRestoreFocus = (compact || menuOpen.value) && navigation.value?.contains(document.activeElement);
  closeMenu();
  closeModules();
  if (shouldRestoreFocus) nextTick(() => menuToggle.value?.focus({ preventScroll: true }));
});
watch(() => route.path, () => {
  closeMenu();
  closeModules();
});
watch(() => dash.value.open, open => { if (open) closeMenu(); });

onMounted(() => {
  measureNavigation();
  if (typeof ResizeObserver === 'function') {
    resizeObserver = new ResizeObserver(scheduleMeasurement);
    resizeObserver.observe(topbar.value);
    resizeObserver.observe(navigation.value);
  }
  labelObserver = new MutationObserver(scheduleMeasurement);
  labelObserver.observe(navigation.value.querySelector('.module-nav'), { childList: true, subtree: true, characterData: true });
  document.fonts?.ready.then(scheduleMeasurement);
  window.addEventListener('resize', scheduleMeasurement);
  document.addEventListener('pointerdown', handleOutsidePointer);
  document.addEventListener('keydown', handleEscape, true);
});

onBeforeUnmount(() => {
  resizeObserver?.disconnect();
  labelObserver?.disconnect();
  cancelAnimationFrame(measurementFrame);
  window.removeEventListener('resize', scheduleMeasurement);
  document.removeEventListener('pointerdown', handleOutsidePointer);
  document.removeEventListener('keydown', handleEscape, true);
});
</script>

<style src="./topbar.css"></style>
