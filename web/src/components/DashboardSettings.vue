<template>
  <Teleport to="body">
    <div v-if="open" class="settings-host" :class="{ 'is-peeking': peeking }">
      <div class="settings-scrim" @click="close"></div>
      <button v-if="peeking" ref="peekButton" class="settings-resume" type="button" @click="togglePeek">
        <i></i>继续编辑看板
      </button>
      <section ref="drawer" class="settings-drawer" role="dialog" :aria-modal="narrow ? 'true' : undefined"
        aria-labelledby="dashboard-settings-heading">
        <header class="settings-header">
          <div>
            <div class="settings-live"><i></i>实时预览</div>
            <h2 id="dashboard-settings-heading">看板配置</h2>
            <p>修改即时反映到看板，保存后在本项目生效。</p>
          </div>
          <button ref="closeButton" class="settings-icon" type="button" :disabled="saving" aria-label="关闭看板配置" @click="close">×</button>
        </header>

        <form class="settings-form" novalidate @submit.prevent="save">
          <div class="settings-nav" role="group" aria-label="配置类别" :inert="saving">
            <button type="button" :aria-pressed="activeTab === 'panels'" @click="activeTab = 'panels'">组件布局</button>
            <button type="button" :aria-pressed="activeTab === 'general'" @click="activeTab = 'general'">看板设置</button>
          </div>

          <div class="settings-content" :inert="saving">
            <section v-if="activeTab === 'panels'" aria-labelledby="dashboard-panels-heading">
              <header class="settings-section-head">
                <div>
                  <h3 id="dashboard-panels-heading">展示组件</h3>
                  <p>拖动或使用箭头排序，展开组件可调整样式。</p>
                </div>
                <span class="settings-count">{{ visibleCount }} / {{ draft.panels.length }} 显示</span>
              </header>
              <ul class="settings-panels">
                <li
                  v-for="(panel, index) in draft.panels" :key="panel.id"
                  class="settings-panel"
                  :class="{ 'is-expanded': selectedId === panel.id, 'is-hidden': !panel.visible, 'is-drop-target': dragTarget === panel.id }"
                  @dragover="dragOver($event, panel)" @drop="drop($event, index)"
                >
                  <div class="settings-panel-row">
                    <span
                      class="settings-grip" draggable="true" aria-hidden="true" title="拖动排序"
                      @dragstart="startDrag($event, panel.id)" @dragend="endDrag"
                    >⠿</span>
                    <button
                      type="button" class="settings-panel-toggle"
                      :aria-expanded="selectedId === panel.id"
                      :aria-controls="'settings-panel-' + panel.id"
                      @click="selectedId = selectedId === panel.id ? '' : panel.id"
                    >
                      <span class="settings-panel-name">{{ panel.label || definition(panel.id).label || panel.id }}</span>
                      <span class="settings-panel-summary">
                        <span :class="'is-' + definition(panel.id).domain">{{ domainNames[definition(panel.id).domain] || '运营' }}</span>
                        <span>{{ spanLabel(panel) }} · {{ heightLabel(panel) }}</span>
                      </span>
                    </button>
                    <label class="settings-visibility" :title="panel.visible ? '隐藏组件' : '显示组件'">
                      <input v-model="panel.visible" type="checkbox" :aria-label="'显示 ' + (panel.label || panel.id)">
                      <span aria-hidden="true"></span>
                    </label>
                    <button
                      type="button" class="settings-icon settings-order" :disabled="index === 0"
                      :aria-label="'上移 ' + (panel.label || panel.id)" title="上移"
                      @click="move(index, index - 1)"
                    >↑</button>
                    <button
                      type="button" class="settings-icon settings-order" :disabled="index === draft.panels.length - 1"
                      :aria-label="'下移 ' + (panel.label || panel.id)" title="下移"
                      @click="move(index, index + 1)"
                    >↓</button>
                  </div>

                  <div v-if="selectedId === panel.id" :id="'settings-panel-' + panel.id" class="settings-panel-detail">
                    <div class="settings-fields">
                      <label>组件名称<input v-model="panel.label" maxlength="40" required></label>
                      <label>副标题<input v-model="panel.caption" maxlength="80" placeholder="使用默认副标题"></label>
                      <label>宽度
                        <select v-model="panel.span">
                          <option v-for="option in spanOptions" :key="option.value" :value="option.value">{{ option.label }}</option>
                        </select>
                      </label>
                      <label>高度
                        <select v-model="panel.height">
                          <option v-for="option in heightOptions" :key="option.value" :value="option.value">{{ option.label }}</option>
                        </select>
                      </label>
                      <label v-if="definition(panel.id).charts?.length > 1">呈现方式
                        <select v-model="panel.chart">
                          <option v-for="option in definition(panel.id).charts" :key="option.value" :value="option.value">{{ option.label }}</option>
                        </select>
                      </label>
                      <label v-if="definition(panel.id).days">统计时段
                        <select v-model="panel.days">
                          <option v-for="days in dayOptions" :key="days" :value="days">最近 {{ days }} 天</option>
                        </select>
                      </label>
                      <label v-if="definition(panel.id).limit">显示条数
                        <select v-model="panel.limit">
                          <option v-for="limit in limitOptions" :key="limit" :value="limit">{{ limit }} 条</option>
                        </select>
                      </label>
                    </div>

                    <details v-if="panel.id === 'task-overview'" class="settings-metrics">
                      <summary>指标卡 <span>{{ panel.metrics?.length || 0 }} / 6</span></summary>
                      <div v-for="(metric, metricIndex) in panel.metrics" :key="metricIndex" class="settings-metric">
                        <div class="settings-metric-head">
                          <label>数据指标
                            <select :value="metric.metric" @change="chooseMetric(metric, $event.target.value)">
                              <option v-if="!metricOptionsByPath.has(metric.metric)" :value="metric.metric">{{ metric.metric }}</option>
                              <option
                                v-for="option in dashboardMetricOptions" :key="option.metric"
                                :value="option.metric" :disabled="option.metric !== metric.metric && panel.metrics.some(item => item.metric === option.metric)"
                              >{{ option.label }}</option>
                            </select>
                          </label>
                          <button
                            class="settings-icon" type="button" :disabled="panel.metrics.length < 2"
                            :aria-label="'移除指标 ' + metric.label" title="移除指标"
                            @click="panel.metrics.splice(metricIndex, 1)"
                          >×</button>
                        </div>
                        <div class="settings-fields settings-metric-fields">
                          <label>显示名称<input v-model="metric.label" maxlength="20" required></label>
                          <label>单位<input v-model="metric.unit" maxlength="8"></label>
                          <label class="settings-goal">目标来源
                            <select :value="goalSource(metric.goal)" @change="setGoalSource(metric, $event.target.value)">
                              <option value="">无目标</option>
                              <option v-for="option in goalOptions" :key="option.value" :value="option.value">{{ option.label }}</option>
                              <option value="custom">自定义目标</option>
                            </select>
                          </label>
                          <label v-if="goalSource(metric.goal) === 'custom'" class="settings-goal">目标数值
                            <input :value="metric.goal" type="number" min="0" step="any" required @input="metric.goal = $event.target.value">
                          </label>
                        </div>
                      </div>
                      <div class="settings-metric-actions">
                        <button
                          class="settings-button" type="button"
                          :disabled="panel.metrics?.length >= 6 || !nextMetric(panel)"
                          @click="addMetric(panel)"
                        >＋ 添加指标</button>
                        <button class="settings-text-button" type="button" @click="restoreMetrics(panel)">恢复默认指标</button>
                      </div>
                    </details>
                  </div>
                </li>
              </ul>
            </section>

            <section v-else aria-labelledby="dashboard-general-heading">
              <header class="settings-section-head">
                <div>
                  <h3 id="dashboard-general-heading">基础设置</h3>
                  <p>目标用于看板中的指标卡和目标提示。</p>
                </div>
              </header>
              <div class="settings-fields settings-general-fields">
                <label class="settings-wide">看板标题<input v-model="draft.title" maxlength="60" required></label>
                <label>刷新周期（秒）<input v-model.number="draft.refreshSeconds" type="number" min="1" max="300" required></label>
                <label>今日任务目标<input v-model.number="draft.taskTarget" type="number" min="1" max="10000000" required></label>
                <label>完成率目标（%）<input v-model.number="draft.taskRateTarget" type="number" min="0" max="100" step="0.1" required></label>
                <label>库位占用目标（%）<input v-model.number="draft.cellTarget" type="number" min="0" max="100" step="0.1" required></label>
              </div>
            </section>
          </div>

          <footer class="settings-foot">
            <p v-if="message" class="settings-error" role="alert">{{ message }}</p>
            <p v-else class="settings-updated">
              {{ dashboard.updatedAt ? '最近保存 ' + formatTime(dashboard.updatedAt) + ' · ' + (dashboard.updatedBy || '系统') : '尚未保存自定义配置' }}
            </p>
            <div class="settings-actions">
              <button type="button" class="settings-button settings-peek" :disabled="saving" @click="togglePeek">查看效果</button>
              <div class="settings-save-actions">
                <button type="button" class="settings-button" :disabled="saving" @click="close">取消</button>
                <button type="submit" class="settings-button primary" :disabled="saving">{{ saving ? '保存中…' : '保存配置' }}</button>
              </div>
            </div>
          </footer>
        </form>
      </section>
    </div>
  </Teleport>
</template>

<script setup>
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import {
  clearDashboardPreview, createDashboardDraft, dashboard, dashboardMetricOptions, dashboardPanelDefinitions,
  defaultDashboardMetrics, saveDashboardConfig, setDashboardPreview
} from '../store/dashboard';
import { project } from '../store/project';

const props = defineProps({ open: Boolean, panelId: String });
const emit = defineEmits(['close', 'peek']);
const draft = ref({ panels: [] });
const activeTab = ref('panels');
const selectedId = ref('');
const saving = ref(false);
const message = ref('');
const peeking = ref(false);
const narrow = ref(false);
const drawer = ref(null);
const closeButton = ref(null);
const peekButton = ref(null);
const dragTarget = ref('');
let draggedId = '';
let entry = null;
let narrowViewport = null;

const panelDefinitions = new Map(dashboardPanelDefinitions.map(panel => [panel.id, panel]));
const metricOptionsByPath = new Map(dashboardMetricOptions.map(option => [option.metric, option]));
const definition = id => panelDefinitions.get(id) || {};
const domainNames = { task: '任务', cell: '库位', alarm: '告警', device: '设备' };
const spanOptions = [
  { value: 3, label: '1/4 宽' },
  { value: 4, label: '1/3 宽' },
  { value: 6, label: '半宽' },
  { value: 8, label: '2/3 宽' },
  { value: 12, label: '整行' }
];
const heightOptions = [
  { value: 'compact', label: '紧凑' },
  { value: 'standard', label: '标准' },
  { value: 'tall', label: '加高' }
];
const dayOptions = [3, 5, 7];
const limitOptions = [3, 5, 8];
const goalOptions = [
  { value: 'taskTarget', label: '今日任务目标' },
  { value: 'taskRateTarget', label: '完成率目标' },
  { value: 'cellTarget', label: '库位占用目标' }
];
const visibleCount = computed(() => draft.value.panels.filter(panel => panel.visible).length);
const spanLabel = panel => spanOptions.find(option => option.value === panel.span)?.label || '默认宽度';
const heightLabel = panel => heightOptions.find(option => option.value === panel.height)?.label || '默认高度';
const nextMetric = panel => dashboardMetricOptions.find(option => !panel.metrics?.some(metric => metric.metric === option.metric));

function chooseMetric(metric, path) {
  const selected = metricOptionsByPath.get(path);
  if (selected) Object.assign(metric, { ...selected, goal: selected.goal ?? null });
}

function addMetric(panel) {
  const selected = nextMetric(panel);
  if (selected) {
    panel.metrics ||= [];
    panel.metrics.push({ ...selected });
  }
}

function restoreMetrics(panel) {
  panel.metrics = defaultDashboardMetrics.map(metric => ({ ...metric }));
}

function goalSource(goal) {
  if (goal == null) return '';
  return goalOptions.some(option => option.value === goal) ? goal : 'custom';
}

function setGoalSource(metric, value) {
  metric.goal = value === 'custom' ? '0' : value || null;
}

function move(from, to) {
  const panels = draft.value.panels;
  if (from === to || from < 0 || to < 0 || to >= panels.length) return;
  const [panel] = panels.splice(from, 1);
  panels.splice(to, 0, panel);
  panels.forEach((item, index) => { item.order = index + 1; });
}

function startDrag(event, id) {
  draggedId = id;
  event.dataTransfer.effectAllowed = 'move';
  event.dataTransfer.setData('text/plain', id);
}

function dragOver(event, panel) {
  if (!draggedId) return;
  event.preventDefault();
  event.dataTransfer.dropEffect = 'move';
  dragTarget.value = draggedId === panel.id ? '' : panel.id;
}

function endDrag() {
  draggedId = '';
  dragTarget.value = '';
}

function drop(event, index) {
  if (!draggedId) return;
  event.preventDefault();
  move(draft.value.panels.findIndex(panel => panel.id === draggedId), index);
  endDrag();
}

function formatTime(value) {
  return new Date(value).toLocaleString('zh-CN', { hour12: false });
}

function togglePeek() {
  peeking.value = !peeking.value;
  emit('peek', peeking.value);
  nextTick(() => (peeking.value ? peekButton.value : closeButton.value)?.focus());
}

function close() {
  if (!saving.value) emit('close');
}

function handleKeyboard(event) {
  if (!props.open || event.defaultPrevented) return;
  if (event.key === 'Escape') {
    event.preventDefault();
    event.stopPropagation();
    close();
  }
  if (event.key !== 'Tab' || !narrow.value || peeking.value || !drawer.value) return;
  const controls = [...drawer.value.querySelectorAll('button:not(:disabled), input, select, summary')]
    .filter(element => !element.closest('[inert]') && element.getClientRects().length > 0);
  const index = controls.indexOf(document.activeElement);
  const target = event.shiftKey ? controls[controls.length - 1] : controls[0];
  if (index === -1 || index === (event.shiftKey ? 0 : controls.length - 1)) {
    event.preventDefault();
    target?.focus();
  }
}

function checkRange(value, minimum, maximum, integer = false) {
  return Number.isFinite(value) && value >= minimum && value <= maximum && (!integer || Number.isInteger(value));
}

function validationError(config) {
  if (String(config.title ?? '').trim().length < 2) return { tab: 'general', text: '看板标题至少需要 2 个字符。' };
  if (!checkRange(config.refreshSeconds, 1, 300, true)) return { tab: 'general', text: '刷新周期请输入 1 至 300 秒之间的整数。' };
  if (!checkRange(config.taskTarget, 1, 10000000, true)) return { tab: 'general', text: '今日任务目标请输入 1 至 10000000 之间的整数。' };
  if (!checkRange(config.taskRateTarget, 0, 100) || !checkRange(config.cellTarget, 0, 100)) {
    return { tab: 'general', text: '完成率与库位占用目标请输入 0 至 100 之间的数值。' };
  }
  if (!visibleCount.value) return { tab: 'panels', text: '请至少显示一个组件。' };
  for (const panel of config.panels) {
    if (!String(panel.label ?? '').trim()) return { tab: 'panels', panel: panel.id, text: '请输入组件名称。' };
    for (const metric of panel.metrics || []) {
      if (!String(metric.label ?? '').trim()) return { tab: 'panels', panel: panel.id, text: '请输入指标的显示名称。' };
      if (goalSource(metric.goal) === 'custom' && (!String(metric.goal).trim() || !checkRange(Number(metric.goal), 0, Number.MAX_VALUE))) {
        return { tab: 'panels', panel: panel.id, text: '自定义目标请输入大于或等于 0 的数值。' };
      }
    }
  }
  return null;
}

async function save() {
  const config = draft.value;
  if (saving.value) return;
  const invalid = validationError(config);
  if (invalid) {
    activeTab.value = invalid.tab;
    if (invalid.panel) selectedId.value = invalid.panel;
    message.value = invalid.text;
    return;
  }
  saving.value = true;
  message.value = '';
  try {
    await saveDashboardConfig(config);
    if (props.open && draft.value === config && project.code === config.id) emit('close');
  } catch (error) {
    if (props.open && draft.value === config && project.code === config.id) message.value = error.message;
  } finally {
    if (draft.value === config) saving.value = false;
  }
}

watch(() => props.open, open => {
  peeking.value = false;
  emit('peek', false);
  if (open) {
    entry = document.activeElement;
    draft.value = createDashboardDraft();
    setDashboardPreview(draft.value);
    activeTab.value = 'panels';
    selectedId.value = props.panelId || '';
    saving.value = false;
    message.value = '';
    nextTick(() => closeButton.value?.focus());
    return;
  }
  clearDashboardPreview();
  endDrag();
  const previousEntry = entry;
  entry = null;
  if (previousEntry?.isConnected) nextTick(() => previousEntry.focus());
}, { immediate: true });

watch(() => props.panelId, id => {
  if (props.open && id) {
    activeTab.value = 'panels';
    selectedId.value = id;
  }
});

watch(() => project.code, () => {
  if (props.open) {
    clearDashboardPreview();
    emit('close');
  }
}, { flush: 'sync' });

function updateViewport() {
  narrow.value = narrowViewport.matches;
}

onMounted(() => {
  narrowViewport = window.matchMedia('(max-width: 900px)');
  narrowViewport.addEventListener('change', updateViewport);
  updateViewport();
  document.addEventListener('keydown', handleKeyboard, true);
});
onBeforeUnmount(() => {
  narrowViewport?.removeEventListener('change', updateViewport);
  document.removeEventListener('keydown', handleKeyboard, true);
  if (props.open) clearDashboardPreview();
});
</script>

<style scoped>
.settings-host {
  --drawer-border: #25445a;
  --drawer-text: #d6e8f7;
  --drawer-muted: #95aec2;
  --drawer-active: #68e3ce;
  position: fixed;
  z-index: 100;
  inset: 0;
  pointer-events: none;
  font-family: system-ui, "Microsoft YaHei", sans-serif;
}

.settings-drawer {
  position: absolute;
  inset: 16px 16px 16px auto;
  box-sizing: border-box;
  display: flex;
  flex-direction: column;
  width: min(430px, 40vw);
  overflow: hidden;
  color: var(--drawer-text);
  border: 1px solid var(--drawer-border);
  border-radius: 16px;
  background: #0b1826;
  box-shadow: 0 20px 70px #020711aa, 0 0 0 1px #52ccee12;
  pointer-events: auto;
}

.settings-header {
  display: flex;
  justify-content: space-between;
  align-items: flex-start;
  gap: 12px;
  padding: 20px 19px 16px;
  background: radial-gradient(ellipse at 10% 0%, #163449, transparent 80%), #0e1e2c;
}

.settings-header h2 {
  margin: 5px 0;
  color: #ecf6fe;
  font-size: 22px;
  font-weight: 650;
  line-height: 1.2;
}

.settings-header p,
.settings-section-head p {
  margin: 0;
  color: var(--drawer-muted);
  font-size: 12px;
  line-height: 1.6;
}

.settings-live {
  display: flex;
  align-items: center;
  gap: 7px;
  color: var(--drawer-active);
  font-size: 11px;
}

.settings-live i,
.settings-resume i {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: #6ee6c2;
  box-shadow: 0 0 10px #6ee6c266;
}

.settings-form {
  display: flex;
  flex-direction: column;
  min-height: 0;
  flex: 1;
}

.settings-nav {
  display: flex;
  gap: 17px;
  flex: 0 0 auto;
  padding: 0 19px;
  border-bottom: 1px solid #203649;
  background: #0e1e2c;
}

.settings-nav button {
  padding: 9px 1px 10px;
  border: 0;
  border-bottom: 2px solid transparent;
  background: transparent;
  color: var(--drawer-muted);
  font: inherit;
  font-size: 13px;
  cursor: pointer;
}

.settings-nav button[aria-pressed="true"] {
  border-bottom-color: var(--drawer-active);
  color: var(--drawer-active);
}

.settings-content {
  flex: 1;
  min-height: 0;
  padding: 17px 18px 20px;
  overflow: auto;
  overscroll-behavior: contain;
  scrollbar-color: #325267 #0b1826;
}

.settings-section-head {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 10px;
  margin-bottom: 13px;
}

.settings-section-head h3 {
  margin: 0 0 4px;
  color: #e4f0fa;
  font-size: 14px;
  font-weight: 650;
}

.settings-count {
  flex: 0 0 auto;
  padding: 4px 7px;
  border: 1px solid #315568;
  border-radius: 5px;
  background: #142b3a;
  color: #9cd2e1;
  font-size: 10px;
  font-variant-numeric: tabular-nums;
}

.settings-panels {
  display: grid;
  gap: 7px;
  margin: 0;
  padding: 0;
  list-style: none;
}

.settings-panel {
  overflow: hidden;
  border: 1px solid #223a4e;
  border-radius: 8px;
  background: #102131;
}

.settings-panel.is-expanded {
  border-color: #316b6a;
}

.settings-panel.is-drop-target {
  border-color: var(--drawer-active);
  box-shadow: 0 0 0 1px var(--drawer-active) inset;
}

.settings-panel-row {
  display: flex;
  align-items: center;
  gap: 5px;
  min-height: 51px;
  padding: 4px 7px 4px 5px;
}

.settings-grip {
  flex: 0 0 auto;
  padding: 3px 3px;
  color: #7493aa;
  font-size: 17px;
  cursor: grab;
  user-select: none;
}

.settings-grip:active {
  cursor: grabbing;
}

.settings-panel-toggle {
  position: relative;
  display: flex;
  min-width: 0;
  flex: 1;
  flex-direction: column;
  align-items: flex-start;
  gap: 3px;
  padding: 4px 16px 4px 0;
  border: 0;
  background: transparent;
  color: inherit;
  text-align: left;
  cursor: pointer;
}

.settings-panel-toggle::after {
  content: "";
  position: absolute;
  top: 13px;
  right: 6px;
  width: 5px;
  height: 5px;
  border: solid #87a4b8;
  border-width: 0 1px 1px 0;
  transform: rotate(45deg);
}

.settings-panel-toggle[aria-expanded="true"]::after {
  top: 16px;
  transform: rotate(225deg);
}

.settings-panel-name {
  max-width: 100%;
  overflow: hidden;
  color: #dbe9f5;
  font-size: 13px;
  font-weight: 570;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.settings-panel-summary {
  display: flex;
  flex-wrap: wrap;
  gap: 7px;
  color: var(--drawer-muted);
  font-size: 10px;
}

.settings-panel.is-hidden .settings-panel-name,
.settings-panel.is-hidden .settings-panel-summary span {
  color: #8ba2b4;
}

.settings-panel-summary .is-task { color: #84c9ff; }
.settings-panel-summary .is-cell { color: #7ee4c9; }
.settings-panel-summary .is-alarm { color: #fac286; }
.settings-panel-summary .is-device { color: #c9b4fb; }

.settings-icon,
.settings-button,
.settings-text-button,
.settings-resume {
  border: 1px solid #355468;
  border-radius: 5px;
  background: #152b3b;
  color: var(--drawer-text);
  font: inherit;
  cursor: pointer;
}

.settings-icon {
  display: grid;
  flex: 0 0 auto;
  place-items: center;
  width: 31px;
  height: 31px;
  padding: 0;
  font-size: 20px;
  line-height: 1;
}

.settings-order {
  width: 27px;
  height: 27px;
  font-size: 13px;
}

.settings-icon:disabled,
.settings-button:disabled {
  opacity: .4;
  cursor: default;
}

.settings-icon:hover:not(:disabled),
.settings-button:hover:not(:disabled),
.settings-resume:hover {
  border-color: #5c8daa;
  background: #203d50;
  color: #effbff;
}

.settings-visibility {
  position: relative;
  display: flex;
  align-items: center;
  margin-right: 2px;
}

.settings-visibility input {
  position: absolute;
  inset: 0;
  width: 100%;
  height: 100%;
  margin: 0;
  opacity: 0;
  cursor: pointer;
}

.settings-visibility span {
  display: block;
  width: 30px;
  height: 17px;
  border: 1px solid #4b6275;
  border-radius: 12px;
  background: #263b4b;
  pointer-events: none;
}

.settings-visibility span::after {
  display: block;
  width: 11px;
  height: 11px;
  margin: 2px;
  border-radius: 50%;
  background: #9bb3c4;
  content: "";
}

.settings-visibility input:checked + span {
  border-color: #419493;
  background: #215551;
}

.settings-visibility input:checked + span::after {
  transform: translateX(13px);
  background: #9ff0d7;
}

.settings-visibility input:focus-visible + span,
.settings-host button:focus-visible,
.settings-host summary:focus-visible {
  outline: 2px solid var(--drawer-active);
  outline-offset: 2px;
}

.settings-panel-detail {
  padding: 13px 11px;
  border-top: 1px solid #254156;
  background: #0c1b29;
}

.settings-fields {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 10px;
}

.settings-fields label,
.settings-metric-head label {
  display: grid;
  min-width: 0;
  gap: 5px;
  color: var(--drawer-muted);
  font-size: 11px;
}

.settings-fields input,
.settings-fields select,
.settings-metric-head select {
  box-sizing: border-box;
  width: 100%;
  min-width: 0;
  height: 34px;
  padding: 0 7px;
  border: 1px solid #355068;
  border-radius: 5px;
  background: #0a1623;
  color: #dceaf6;
  color-scheme: dark;
  font: inherit;
  font-size: 12px;
}

.settings-fields input::placeholder { color: #7791a6; }

.settings-fields input:focus,
.settings-fields select:focus,
.settings-metric-head select:focus {
  outline: 1px solid var(--drawer-active);
  outline-offset: 0;
}

.settings-general-fields { gap: 14px 10px; }
.settings-wide { grid-column: 1 / -1; }

.settings-metrics {
  margin-top: 12px;
  padding: 0 9px;
  border: 1px solid #274359;
  border-radius: 6px;
  background: #102233;
}

.settings-metrics summary {
  padding: 9px 0;
  color: #d0e5f5;
  font-size: 12px;
  cursor: pointer;
}

.settings-metrics summary span {
  float: right;
  color: var(--drawer-muted);
  font-size: 11px;
}

.settings-metric {
  display: grid;
  gap: 7px;
  padding: 9px 0;
  border-top: 1px solid #294257;
}

.settings-metric-head {
  display: flex;
  align-items: flex-end;
  gap: 8px;
}

.settings-metric-head label { flex: 1; }
.settings-metric-head button { height: 34px; }
.settings-metric-fields { grid-template-columns: minmax(0, 2fr) minmax(0, 1fr); }
.settings-goal { grid-column: 1 / -1; }

.settings-metric-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 7px;
  padding: 6px 0 10px;
}

.settings-text-button {
  padding: 3px 5px;
  border-color: transparent;
  background: transparent;
  color: #a8c6d7;
  font-size: 11px;
}

.settings-text-button:hover { color: #ecfbff; }

.settings-foot {
  flex: 0 0 auto;
  padding: 12px 18px 15px;
  border-top: 1px solid #253d51;
  background: #0e1e2c;
}

.settings-updated,
.settings-error {
  margin: 0 0 10px;
  color: var(--drawer-muted);
  font-size: 11px;
  line-height: 1.5;
}

.settings-error {
  padding: 6px 8px;
  border-radius: 5px;
  background: #4b2831;
  color: #ffd0cd;
}

.settings-actions,
.settings-save-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}

.settings-actions { justify-content: space-between; }

.settings-button {
  min-height: 32px;
  padding: 0 11px;
  font-size: 12px;
}

.settings-button.primary {
  border-color: #4cb8a8;
  background: #1c594f;
  color: #edfcff;
}

.settings-button.primary:hover:not(:disabled) { background: #236e60; }
.settings-scrim { display: none; }

.settings-host.is-peeking .settings-drawer,
.settings-host.is-peeking .settings-scrim { display: none; }

.settings-resume {
  position: absolute;
  right: 16px;
  bottom: max(16px, env(safe-area-inset-bottom));
  display: flex;
  align-items: center;
  gap: 8px;
  min-height: 40px;
  padding: 0 13px;
  box-shadow: 0 8px 26px #020711aa;
  pointer-events: auto;
  font-size: 13px;
}

@media (max-width: 900px) {
  .settings-scrim {
    position: absolute;
    inset: 0;
    display: block;
    background: #02091290;
    pointer-events: auto;
  }

  .settings-drawer {
    inset: 10px 10px 10px auto;
    width: min(430px, calc(100% - 20px));
  }

  .settings-resume {
    right: 12px;
    bottom: max(12px, env(safe-area-inset-bottom));
  }
}

@media (pointer: coarse) {
  .settings-order {
    width: 34px;
    height: 34px;
  }

  .settings-visibility {
    min-height: 34px;
  }
}
</style>
