import { reactive, shallowRef } from 'vue';
import { apiRequest } from '../api';
import { project } from './project';

const chartChoices = (...pairs) => pairs.map(([value, label]) => ({ value, label }));

export const dashboardPanelDefinitions = [
  { id: 'task-overview', label: '任务总览', domain: 'task', icon: 'summary', span: 12, height: 'compact',
    chart: 'ring', charts: chartChoices(['ring', '环形进度'], ['bar', '条形进度']) },
  { id: 'task-trend', label: '任务趋势', domain: 'task', icon: 'trend', span: 8, height: 'standard',
    chart: 'bar', charts: chartChoices(['bar', '堆叠柱状'], ['line', '多线趋势']), days: 7 },
  { id: 'task-type', label: '任务类型占比', domain: 'task', icon: 'pie', span: 4, height: 'standard',
    chart: 'ring', charts: chartChoices(['ring', '环形分布'], ['bar', '横向条形']) },
  { id: 'cell-heatmap', label: '库位占用矩阵', domain: 'cell', icon: 'grid', span: 8, height: 'tall',
    chart: 'heatmap', charts: chartChoices(['heatmap', '分层热力图'], ['bar', '巷道余量']) },
  { id: 'alarm-list', label: '实时告警', domain: 'alarm', icon: 'alert', span: 4, height: 'tall', limit: 8 },
  { id: 'device-state', label: '设备运行状态', domain: 'alarm', icon: 'device', span: 4, height: 'standard',
    chart: 'ring', charts: chartChoices(['ring', '环形分布'], ['bar', '横向条形']) },
  { id: 'cell-data', label: '库位数据', domain: 'cell', icon: 'cube', span: 4, height: 'standard',
    chart: 'bar', charts: chartChoices(['bar', '占用比例'], ['stacked', '占用与余量']) },
  { id: 'alarm-data', label: '报警数据', domain: 'alarm', icon: 'trend', span: 4, height: 'standard',
    chart: 'bar', charts: chartChoices(['bar', '堆叠柱状'], ['line', '多线趋势']), days: 7 },
  { id: 'alarm-reasons', label: '报警成因排行', domain: 'alarm', icon: 'rank', span: 6, height: 'standard', limit: 5 },
  { id: 'capacity-pressure', label: '库容压力', domain: 'cell', icon: 'capacity', span: 6, height: 'standard' }
];

export const dashboardMetricOptions = [
  { metric: 'task.total', label: '今日任务', unit: '条', goal: 'taskTarget' },
  { metric: 'task.rate', label: '任务完成率', unit: '%', goal: 'taskRateTarget' },
  { metric: 'cell.pct', label: '库位占用率', unit: '%', goal: 'cellTarget' },
  { metric: 'task.active', label: '在办任务', unit: '条' },
  { metric: 'task.done', label: '已完成任务', unit: '条' },
  { metric: 'task.cycle', label: '平均节拍', unit: 's' },
  { metric: 'cell.total', label: '库位总数', unit: '个' },
  { metric: 'cell.occ', label: '已占用库位', unit: '个' },
  { metric: 'cell.free', label: '空闲库位', unit: '个' },
  { metric: 'dev.total', label: '设备总数', unit: '台' },
  { metric: 'dev.work', label: '执行任务设备', unit: '台' },
  { metric: 'dev.alarm', label: '报警设备', unit: '台' },
  { metric: 'alarm.today', label: '今日报警', unit: '次' },
  { metric: 'alarm.pending', label: '待处理报警', unit: '条' },
  { metric: 'alarm.rate', label: '报警处理率', unit: '%' }
];

export const defaultDashboardMetrics = dashboardMetricOptions.slice(0, 4);

const defaults = {
  title: 'WCS 数字孪生 · 作业看板',
  refreshSeconds: 2,
  taskTarget: 1600,
  taskRateTarget: 98,
  cellTarget: 85,
  updatedAt: null,
  updatedBy: null
};

const panelFields = ['span', 'height', 'chart', 'days', 'limit'];
const definitionsById = new Map(dashboardPanelDefinitions.map(panel => [panel.id, panel]));

function withPanelDefaults(definition, saved) {
  const { id, label } = definition;
  const panel = { id, label, visible: true, ...saved };
  for (const field of panelFields) {
    if (panel[field] == null && definition[field] != null) panel[field] = definition[field];
  }
  if (definition.charts && !definition.charts.some(choice => choice.value === panel.chart)) {
    panel.chart = definition.chart;
  }
  if (id === 'alarm-reasons' && panel.label === '报警成因 TOP5') panel.label = label;
  return panel;
}

function initializePanels(configured = []) {
  const savedById = new Map(configured.map(panel => [panel.id, panel]));
  return dashboardPanelDefinitions
    .map((definition, index) => {
      const saved = savedById.get(definition.id);
      return withPanelDefaults(definition, { order: saved?.order ?? 25 + index, ...saved });
    })
    .sort((a, b) => a.order - b.order)
    .map((panel, index) => ({ ...panel, order: index + 1 }));
}

export const dashboard = reactive({ ...defaults, id: 'default', panels: initializePanels(), loading: false, error: '' });
export const dashboardPreview = shallowRef(null);

let revision = 0;
let extraPanels = [];

function applyConfig(id, config = {}) {
  const saved = config.panels ?? [];
  extraPanels = saved.filter(panel => !definitionsById.has(panel.id));
  Object.assign(dashboard, defaults, config, { id, panels: initializePanels(saved), loading: false, error: '' });
}

function configPath(code) {
  return code === 'default' ? '/api/dashboard/config' : `/api/dashboard/config?project=${encodeURIComponent(code)}`;
}

export function createDashboardDraft() {
  const { id, title, refreshSeconds, taskTarget, taskRateTarget, cellTarget, panels } = dashboard;
  return {
    id, title, refreshSeconds, taskTarget, taskRateTarget, cellTarget,
    panels: panels.map(panel => {
      const metrics = panel.id === 'task-overview' && !panel.metrics?.length ? defaultDashboardMetrics : panel.metrics;
      return { ...panel, metrics: metrics?.map(metric => ({ ...metric })) };
    })
  };
}

export function setDashboardPreview(config) {
  if (config?.id === project.code) dashboardPreview.value = config;
}

export function clearDashboardPreview() {
  dashboardPreview.value = null;
}

export async function loadDashboardConfig() {
  const code = project.code || 'default';
  const request = ++revision;
  if (dashboard.id !== code) {
    clearDashboardPreview();
    applyConfig(code);
  }
  dashboard.loading = true;
  dashboard.error = '';
  try {
    const config = await apiRequest(configPath(code));
    if (request === revision && code === project.code) applyConfig(code, config);
    return config;
  } catch (error) {
    if (request === revision && code === project.code) {
      dashboard.loading = false;
      dashboard.error = error.message;
    }
    throw error;
  }
}

export async function saveDashboardConfig(config) {
  const code = project.code || 'default';
  if (config.id !== code || dashboard.id !== code) throw new Error('项目已切换，请重新打开看板配置。');
  dashboard.error = '';
  const panels = [...config.panels, ...extraPanels].map((panel, index) => ({ ...panel, order: index + 1 }));
  try {
    const saved = await apiRequest(configPath(code), {
      method: 'PUT', body: JSON.stringify({ ...config, panels })
    });
    if (code === project.code && dashboard.id === code) {
      revision++;
      applyConfig(code, saved);
    }
    return saved;
  } catch (error) {
    if (code === project.code) dashboard.error = error.message;
    throw error;
  }
}
