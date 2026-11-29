<template>
  <section id="dash" ref="board" class="dash ops-dashboard"
    :class="{ on: dash.open, 'is-editing': editing, 'is-tv': television }" :style="presentationStyle"
    aria-label="WCS 数据看板" :aria-hidden="!dash.open" :inert="!dash.open">
    <template v-if="dash.open">
      <header class="ops-top">
        <div class="ops-identity">
          <span class="ops-mark"><svg viewBox="0 0 24 24" aria-hidden="true"><path :d="icons.grid" /></svg></span>
          <span>{{ projectName }}</span>
        </div>
        <div class="ops-actions">
          <span class="ops-sync" :class="{ waiting: !snapshot }">
            <i></i>{{ snapshot ? '孪生快照' : '等待快照' }}<b v-if="snapshot">{{ dash.updatedAt }}</b>
          </span>
          <button type="button" class="ops-action ops-fullscreen" :aria-pressed="fullscreen || fullscreenFallback"
            :aria-label="fullscreenLabel" :title="fullscreenLabel" @click="toggleFullscreen">
            <svg viewBox="0 0 24 24" aria-hidden="true"><path :d="fullscreen || fullscreenFallback ? icons.shrink : icons.expand" /></svg>
            <span>{{ fullscreenLabel }}</span>
          </button>
          <button v-if="can('manage:dashboard')" ref="configureButton" type="button" class="ops-action ops-configure"
            :disabled="dashboard.loading || settingsOpen" :aria-expanded="settingsOpen" @click="openSettings">
            <svg viewBox="0 0 24 24" aria-hidden="true"><path :d="icons.settings" /></svg>看板配置
          </button>
          <button ref="backButton" type="button" class="ops-action" @click="closeDash">
            <svg viewBox="0 0 24 24" aria-hidden="true"><path :d="icons.back" /></svg>返回孪生
          </button>
        </div>
      </header>

      <div class="ops-scroll">
        <main class="ops-content">
          <header class="ops-heading">
            <div>
              <h1>{{ layout.title || dashboard.title }}</h1>
              <p><span>{{ dash.clock.date }}</span><span>任务与报警含模拟基线</span></p>
            </div>
            <nav class="ops-segments ops-domains" aria-label="看板分类">
              <button v-for="tab in tabs" :key="tab.key" type="button" :aria-pressed="dash.domain === tab.key"
                @click="setDomain(tab.key)">{{ tab.label }}</button>
            </nav>
          </header>
          <p v-if="dashboard.error && !settingsOpen" class="ops-notice" role="status">看板配置 · {{ dashboard.error }}</p>

          <div class="ops-grid" :style="presentationGridStyle">
            <div v-for="row in gridRows" :key="row.panels[0].id" class="ops-grid-row"
              :style="row.columns ? { '--tv-columns': row.columns } : undefined">
              <article v-for="panel in row.panels" :key="panel.id" :data-panel="panel.id" :data-domain="panel.domain"
                :data-height="panel.height" :style="panelStyle(panel)" class="ops-panel">
                <header class="ops-panel-head">
                  <span class="ops-panel-icon"><svg viewBox="0 0 24 24" aria-hidden="true"><path :d="icons[panel.icon]" /></svg></span>
                  <h2 :title="panel.label">{{ panel.label || panel.defaultLabel }}</h2>
                  <span class="ops-panel-note" :title="panelNote(panel)">{{ panelNote(panel) }}</span>
                </header>
                <div v-if="!snapshot" class="ops-empty ops-panel-body">等待场景数据</div>
                <div v-else-if="panel.id === 'task-overview'" class="ops-panel-body ops-kpi-body">
                  <div class="ops-kpis">
                    <div v-for="(card, index) in kpiCards" :key="index" class="ops-kpi" :style="{ '--metric-color': card.color }">
                      <div class="ops-kpi-values">
                        <span>{{ card.label }}</span>
                        <strong>{{ card.value }}<small>{{ card.unit }}</small></strong>
                        <small v-if="card.goal">{{ card.goal }}</small>
                      </div>
                      <div v-if="panel.chart === 'ring' && card.progress !== null" class="ops-meter-ring"
                        :style="{ '--progress': card.progress + '%' }" :aria-label="card.progressLabel">
                        <span>{{ card.progressText }}</span>
                      </div>
                      <div v-if="panel.chart === 'bar' && card.progress !== null" class="ops-meter-bar"
                        role="img" :aria-label="card.progressLabel">
                        <span><i :style="{ width: card.progress + '%' }"></i></span>
                        <small>{{ card.progressText }}</small>
                      </div>
                    </div>
                  </div>
                </div>

                <div v-else-if="simpleCharts[panel.id]" class="ops-panel-body">
                  <DashChart :builder="simpleCharts[panel.id]" :data="snapshot" :options="chartOptions[panel.id]" :label="panel.label" />
                </div>

                <div v-else-if="panel.id === 'cell-data'" class="ops-panel-body">
                  <div class="ops-mini-stats">
                    <div v-for="item in cellCards" :key="item.label">
                      <span>{{ item.label }}</span><strong>{{ item.value }}</strong>
                    </div>
                  </div>
                  <div class="ops-chart-label">{{ panel.chart === 'stacked' ? '巷道占用与余量' : '巷道占用率' }}</div>
                  <DashChart :builder="cellAisle" :data="snapshot" :options="cellChartOptions" :label="panel.label" />
                </div>

                <div v-else-if="panel.id === 'alarm-data'" class="ops-panel-body">
                  <div class="ops-mini-stats">
                    <div v-for="item in alarmCards" :key="item.label">
                      <span>{{ item.label }}</span><strong>{{ item.value }}</strong>
                    </div>
                  </div>
                  <div class="ops-chart-label">按等级 · 近 {{ panel.days }} 天</div>
                  <DashChart :builder="alarmTrend" :data="snapshot" :options="chartOptions[panel.id]" :label="panel.label" />
                </div>

                <div v-else-if="panel.id === 'alarm-list'" class="ops-panel-body">
                  <div class="ops-alert-tools">
                    <span><b>{{ activeAlarms }}</b> 条待处理</span>
                    <label><input v-model="alarmsActiveOnly" type="checkbox">仅看待处理</label>
                  </div>
                  <ul v-if="alarmEntries.length" class="ops-alert-list">
                    <li v-for="entry in alarmEntries" :key="entry.id" :data-level="entry.level">
                      <component :is="entry.locatable === false ? 'div' : 'button'" class="ops-alert"
                        :type="entry.locatable === false ? undefined : 'button'"
                        :title="entry.locatable === false ? undefined : '在三维场景中定位 ' + entry.who"
                        @click="entry.locatable !== false && locate(entry.id)">
                        <span class="ops-alert-dot"></span>
                        <span class="ops-alert-text">
                          <strong>{{ entry.what }}</strong><small>{{ entry.who }} · {{ entry.t }}</small>
                        </span>
                        <span class="ops-alert-status" :class="{ pending: entry.active }">{{ entry.active ? '处理中' : '已处理' }}</span>
                        <svg v-if="entry.locatable !== false" viewBox="0 0 24 24" aria-hidden="true"><path :d="icons.locate" /></svg>
                      </component>
                    </li>
                  </ul>
                  <div v-else class="ops-empty">{{ alarmsActiveOnly ? '暂无待处理告警' : '暂无告警记录' }}</div>
                </div>

                <div v-else-if="panel.id === 'alarm-reasons'" class="ops-panel-body">
                  <ol v-if="reasonRows.length" class="ops-reasons">
                    <li v-for="(reason, index) in reasonRows" :key="reason.name" :data-level="reason.level">
                      <span class="ops-rank">{{ String(index + 1).padStart(2, '0') }}</span>
                      <span class="ops-reason-main">
                        <span :title="reason.name">{{ reason.name }}</span>
                        <span class="ops-reason-track"><i :style="{ width: reason.width + '%' }"></i></span>
                      </span>
                      <b>{{ reason.n }} <small>次</small></b>
                    </li>
                  </ol>
                  <div v-else class="ops-empty">暂无成因记录</div>
                </div>

                <div v-else-if="panel.id === 'capacity-pressure'" class="ops-panel-body">
                  <div class="ops-capacity-tools">
                    <div class="ops-segments" role="group" aria-label="库容分析楼层">
                      <button v-for="floor in capacityFloors" :key="floor" type="button" :aria-pressed="capacityFloor === floor"
                        @click="capacityFloor = floor">{{ floor === 0 ? '全库' : floor + 'F' }}</button>
                    </div>
                    <span><b>{{ fmt(capacity.free) }}</b> 空位 <span class="ops-capacity-divider"></span>
                      <b :class="{ 'is-over': capacity.over }">{{ capacity.over }}</b> 巷道超目标</span>
                  </div>
                  <DashChart :builder="capacityPressure" :data="capacity" :options="capacityOptions" :label="panel.label" />
                </div>
              </article>
            </div>
          </div>
          <div v-if="!visiblePanels.length" class="ops-empty ops-board-empty">
            当前分类暂无面板<button v-if="dash.domain !== 'all'" type="button" class="ops-action" @click="setDomain('all')">查看总览</button>
          </div>
        </main>
      </div>
      <div v-if="fullscreenFallback" class="ops-fullscreen-note" role="status">大屏布局已开启，浏览器全屏可使用 F11</div>
    </template>
    <DashboardSettings :open="settingsOpen" @close="closeSettings" @peek="peeking = $event" />
  </section>
</template>

<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue';
import DashChart from './DashChart.vue';
import DashboardSettings from './DashboardSettings.vue';
import { callEngine, twin } from '../store/twin';
import { can } from '../store/auth';
import { project } from '../store/project';
import { dashboard, dashboardPanelDefinitions, dashboardPreview, defaultDashboardMetrics } from '../store/dashboard';
import { DC, fmt, taskTrend, taskType, cellHeat, deviceState, cellAisle, alarmTrend, capacityPressure } from '../charts/dash-charts';
import { presentationLayout } from './dashboard-display';

const icons = {
  summary: 'M4 19h16M6 15v-4m6 4V5m6 10V8',
  trend: 'M3 17l5-6 4 3 4-6 5 4M3 21h18',
  pie: 'M11 3a9 9 0 1 0 10 10H11V3Zm3 0v7h7a9 9 0 0 0-7-7Z',
  grid: 'M3 3h7v7H3zm11 0h7v7h-7zM3 14h7v7H3zm11 0h7v7h-7z',
  alert: 'M12 4l8.5 15h-17L12 4Zm0 6v4m0 2.5v.2',
  device: 'M6 6h12v12H6zM9 3v3m6-3v3m-6 12v3m6-3v3M3 9h3m-3 6h3m12-6h3m-3 6h3',
  cube: 'm12 3 8 4.5v9L12 21l-8-4.5v-9L12 3ZM4 7.5l8 4.5 8-4.5M12 12v9',
  rank: 'M5 6h14M5 12h10M5 18h6',
  capacity: 'M3 6h18M3 12h18M3 18h18M7 4v4m10 2v4M10 16v4',
  settings: 'M4 7h16M4 17h16M8 4v6m8 4v6',
  back: 'm11 6-6 6 6 6M5 12h14',
  expand: 'M9 4H4v5m11-5h5v5m0 6v5h-5m-6 0H4v-5',
  shrink: 'M4 9h5V4m11 5h-5V4m5 11h-5v5m-11-5h5v5',
  locate: 'M9 4H4v5m11-5h5v5m0 6v5h-5m-6 0H4v-5m8-6v6m-3-3h6'
};
const tabs = [
  { key: 'all', label: '总览' }, { key: 'task', label: '任务' },
  { key: 'cell', label: '库位' }, { key: 'alarm', label: '报警与设备' }
];
const simpleCharts = {
  'task-trend': taskTrend, 'task-type': taskType, 'cell-heatmap': cellHeat, 'device-state': deviceState
};
const definitions = new Map(dashboardPanelDefinitions.map(panel => [panel.id, panel]));
const metricColors = [DC.cyan, DC.blue, DC.teal, DC.violet, DC.amber, DC.red];
const formatDecimal = value => Number(value).toLocaleString('zh-CN', { maximumFractionDigits: 1 });

const dash = computed(() => twin.dash);
const snapshot = computed(() => dash.value.snapshot);
const board = ref(null);
const settingsOpen = ref(false);
const peeking = ref(false);
const editing = computed(() => settingsOpen.value && !peeking.value);
const viewport = shallowRef({ width: 0, height: 0 });
const fullscreen = ref(false);
const fullscreenFallback = ref(false);
const fullscreenLabel = computed(() => fullscreen.value ? '退出全屏' : fullscreenFallback.value ? '退出大屏' : '电视全屏');
let fullscreenOwned = false;
let resizeObserver;
const configureButton = ref(null);
const backButton = ref(null);
const alarmsActiveOnly = ref(false);
const capacityFloor = ref(0);
const projectName = computed(() => project.capabilities?.name || 'WCS 数字孪生');
const layout = computed(() => dashboardPreview.value?.id === project.code ? dashboardPreview.value : dashboard);
const dashboardMetrics = computed(() => {
  const metrics = layout.value.panels.find(panel => panel.id === 'task-overview')?.metrics;
  return metrics?.length ? metrics.slice(0, 6) : defaultDashboardMetrics;
});
const visiblePanels = computed(() => layout.value.panels
  .filter(panel => panel.visible !== false)
  .map(panel => {
    const definition = definitions.get(panel.id);
    return { ...definition, ...panel, defaultLabel: definition.label };
  })
  .filter(panel => dash.value.domain === 'all' || dash.value.domain === panel.domain)
  .sort((a, b) => a.order - b.order));

const television = computed(() => {
  const { width, height } = viewport.value;
  const requested = fullscreen.value || fullscreenFallback.value;
  return !editing.value && width >= (requested ? 830 : 1000) && height >= 440 && width / height >= 1.2;
});
const televisionLayout = computed(() => {
  if (!television.value) return null;
  const { width, height } = viewport.value;
  return presentationLayout(visiblePanels.value, width, height, dashboardMetrics.value.length);
});
const chartScale = computed(() => televisionLayout.value?.scale);
const presentationStyle = computed(() => television.value ? { '--tv-unit': chartScale.value + 'px' } : undefined);
const gridRows = computed(() => televisionLayout.value?.rows || (visiblePanels.value.length ? [{ panels: visiblePanels.value }] : []));
const presentationGridStyle = computed(() => television.value ? {
  '--tv-rows': gridRows.value.map(row => row.height).join(' ')
} : undefined);
const chartOptions = computed(() => Object.fromEntries(visiblePanels.value.map(panel => [
  panel.id, { chart: panel.chart, days: panel.days, presentationScale: chartScale.value }
])));

const activeAlarms = computed(() => dash.value.log.filter(entry => entry.active).length);
const alarmEntries = computed(() => {
  const limit = layout.value.panels.find(panel => panel.id === 'alarm-list')?.limit ?? 8;
  return dash.value.log.filter(entry => !alarmsActiveOnly.value || entry.active).slice(0, limit);
});
const reasonRows = computed(() => {
  const reasons = snapshot.value?.reasons || [];
  const limit = layout.value.panels.find(panel => panel.id === 'alarm-reasons')?.limit ?? 5;
  const max = reasons[0]?.n || 1;
  return reasons.slice(0, limit).map(reason => ({ ...reason, width: reason.n / max * 100 }));
});

const capacityFloors = computed(() => [0, ...new Set((snapshot.value?.heat || [])
  .filter(cell => cell.floor > 0 && cell.n > 0).map(cell => cell.floor))]);
const capacityOptions = computed(() => {
  const value = metricGoal('cellTarget');
  return {
    target: value != null && value >= 0 && value <= 100 ? value : dashboard.cellTarget,
    presentationScale: chartScale.value
  };
});
const cellChartOptions = computed(() => ({
  ...chartOptions.value['cell-data'],
  target: capacityOptions.value.target
}));
const capacity = computed(() => {
  if (!snapshot.value) return { aisle: [], free: 0, over: 0 };
  const aisles = snapshot.value.aisle;
  const grouped = capacityFloor.value
    ? aisles.map(({ name }, index) => {
        const counts = snapshot.value.heat
          .filter(cell => cell.floor === capacityFloor.value && cell.aisle === index)
          .reduce((total, cell) => ({ occ: total.occ + cell.occ, n: total.n + cell.n }), { occ: 0, n: 0 });
        return { name, ...counts, pct: counts.n ? counts.occ / counts.n * 100 : 0 };
      })
    : aisles;
  return {
    aisle: grouped,
    free: grouped.reduce((total, aisle) => total + aisle.n - aisle.occ, 0),
    over: grouped.filter(aisle => aisle.n > 0 && aisle.pct > capacityOptions.value.target).length
  };
});
watch(capacityFloors, floors => { if (!floors.includes(capacityFloor.value)) capacityFloor.value = 0; });

const cellCards = computed(() => [
  { label: '库位总数', value: fmt(snapshot.value.cell.total) },
  { label: '已占用', value: fmt(snapshot.value.cell.occ) },
  { label: '空库位', value: fmt(snapshot.value.cell.free) }
]);
const alarmCards = computed(() => [
  { label: '今日报警', value: fmt(snapshot.value.alarm.today) },
  { label: '已处理', value: fmt(snapshot.value.alarm.handled) },
  { label: '处理率', value: formatDecimal(snapshot.value.alarm.rate) + '%' }
]);

const kpiCards = computed(() => dashboardMetrics.value.map((metric, index) => {
  const numeric = String(metric.metric || '').split('.').reduce((value, key) => value?.[key], snapshot.value);
  const number = typeof numeric === 'number' && Number.isFinite(numeric) ? numeric : null;
  const goal = metricGoal(metric.goal);
  const ratio = number == null ? null : metric.unit === '%' ? number : goal > 0 ? number / goal * 100 : null;
  const progress = ratio == null ? null : Math.min(100, Math.max(0, ratio));
  const progressText = ratio == null ? '' : formatDecimal(ratio) + '%';
  return {
    label: metric.label, value: number == null ? '–' : formatDecimal(number), unit: metric.unit,
    goal: goal == null ? '' : '目标 ' + formatDecimal(goal) + (metric.unit || ''),
    color: metricColors[index], progress, progressText,
    progressLabel: metric.unit === '%' ? metric.label + ' ' + progressText : '目标达成率 ' + progressText
  };
}));

function metricGoal(goal) {
  if (goal == null || goal === '') return null;
  const value = ['taskTarget', 'taskRateTarget', 'cellTarget'].includes(goal) ? layout.value[goal] : goal;
  return value == null || value === '' || !Number.isFinite(Number(value)) ? null : Number(value);
}

function panelStyle(panel) {
  return { '--panel-span': panel.span, '--panel-tablet-span': Math.max(4, panel.span) };
}

function panelNote(panel) {
  if (panel.caption) return panel.caption;
  const s = snapshot.value;
  const notes = {
    'task-overview': '今日与当前状态',
    'task-trend': '近 ' + panel.days + ' 天 · 平均节拍 ' + (s ? formatDecimal(s.task.cycle) + ' s' : '–'),
    'task-type': '今日分布',
    'cell-heatmap': panel.chart === 'bar' ? '按巷道 · 空闲库位' : '按巷道与货架层 · 占用率',
    'alarm-list': '最近 ' + panel.limit + ' 条 · 可定位',
    'device-state': s ? fmt(s.dev.total) + ' 台设备' : '全部设备',
    'cell-data': '全库统计',
    'alarm-data': s ? '较昨日 ' + (s.alarm.delta > 0 ? '+' : '') + formatDecimal(s.alarm.delta) + '%' : '今日与分级趋势',
    'alarm-reasons': '今日累计 · 前 ' + panel.limit + ' 项',
    'capacity-pressure': '距目标 ' + formatDecimal(capacityOptions.value.target) + '% · 百分点'
  };
  return notes[panel.id];
}

const setDomain = domain => callEngine('setDashDomain', domain);
const closeDash = () => callEngine('closeDash');
const locate = id => callEngine('locateAlarm', id);

function measureBoard() {
  if (!board.value) return;
  const { clientWidth: width, clientHeight: height } = board.value;
  if (width !== viewport.value.width || height !== viewport.value.height) viewport.value = { width, height };
}

function syncFullscreen() {
  fullscreen.value = document.fullscreenElement === document.documentElement;
  if (!fullscreen.value) fullscreenOwned = false;
  else fullscreenFallback.value = false;
  measureBoard();
}

async function toggleFullscreen() {
  if (fullscreen.value) {
    await document.exitFullscreen().catch(syncFullscreen);
    return;
  }
  if (fullscreenFallback.value) {
    fullscreenFallback.value = false;
    return;
  }
  setDomain('all');
  try {
    await document.documentElement.requestFullscreen();
    fullscreenOwned = true;
    syncFullscreen();
    if (!dash.value.open) leaveOwnedFullscreen();
  } catch {
    if (dash.value.open) fullscreenFallback.value = true;
  }
}

function leaveOwnedFullscreen() {
  fullscreenFallback.value = false;
  if (fullscreenOwned && document.fullscreenElement === document.documentElement) {
    document.exitFullscreen().catch(() => {});
  }
}

function handleFullscreenEscape(event) {
  if (!dash.value.open || event.key !== 'Escape' || event.defaultPrevented || settingsOpen.value) return;
  if (!fullscreen.value && !fullscreenFallback.value) return;
  event.preventDefault();
  event.stopPropagation();
  toggleFullscreen();
}

function handleTwinRoute(event) {
  if (!event.detail?.visible) leaveOwnedFullscreen();
}

onMounted(() => {
  measureBoard();
  if (typeof ResizeObserver === 'function') {
    resizeObserver = new ResizeObserver(measureBoard);
    resizeObserver.observe(board.value);
  }
  syncFullscreen();
  window.addEventListener('resize', measureBoard);
  window.addEventListener('wcs:twin-route-hidden', handleTwinRoute);
  document.addEventListener('fullscreenchange', syncFullscreen);
  document.addEventListener('keydown', handleFullscreenEscape, true);
});

onBeforeUnmount(() => {
  resizeObserver?.disconnect();
  window.removeEventListener('resize', measureBoard);
  window.removeEventListener('wcs:twin-route-hidden', handleTwinRoute);
  document.removeEventListener('fullscreenchange', syncFullscreen);
  document.removeEventListener('keydown', handleFullscreenEscape, true);
  leaveOwnedFullscreen();
});

function openSettings() {
  setDomain('all');
  settingsOpen.value = true;
}

function closeSettings(restoreFocus = true) {
  settingsOpen.value = false;
  peeking.value = false;
  if (restoreFocus && dash.value.open) nextTick(() => configureButton.value?.focus());
}

watch(() => [twin.engine.ready, layout.value.refreshSeconds], ([ready, seconds]) => {
  if (ready) callEngine('setDashRefreshInterval', Number(seconds));
}, { immediate: true });

watch(() => project.code, () => closeSettings(false));
watch(() => dash.value.open, open => {
  if (open) {
    alarmsActiveOnly.value = false;
    capacityFloor.value = 0;
    nextTick(() => backButton.value?.focus({ preventScroll: true }));
  } else {
    closeSettings(false);
    leaveOwnedFullscreen();
    const trigger = document.getElementById('btnDash');
    const returnTarget = trigger?.getClientRects().length ? trigger : document.getElementById('workspaceMenuToggle');
    returnTarget?.focus();
  }
});
</script>

<style scoped src="./dashboard.css"></style>
