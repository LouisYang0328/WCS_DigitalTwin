import { reactive } from 'vue';
import { apiRequest } from '../api';

// 项目上下文:当前项目代码、可选项目列表、由后端 capabilities 下发的功能点/页面/主题。
// 页面集合已在服务端按 功能点 × 权限 × 运行模式 过滤,前端只消费不判断。
export const project = reactive({
  code: 'default',
  list: [],
  capabilities: null,
  error: ''
});

export const projectCodeFromRoute = route => route.params?.code || 'default';

export function projectPath(code, suffix = '') {
  return `/p/${encodeURIComponent(code || project.code)}${suffix}`;
}

export async function loadProjects() {
  try {
    project.list = await apiRequest('/api/projects');
  } catch (_) {
    project.list = [];
  }
  return project.list;
}

export async function loadCapabilities(code) {
  const target = code || 'default';
  const capabilities = await apiRequest(`/api/projects/${encodeURIComponent(target)}/capabilities`);
  project.code = target;
  project.capabilities = capabilities;
  project.error = '';
  // 引擎与工程页脚本(assets/js)经这个全局值拼接项目参数,与 Vue 状态同源。
  window.WcsProjectCode = target;
  return capabilities;
}

// capabilities 未加载(旧会话/接口失败)时保持既有行为:功能视为开启,避免入口闪烁消失。
export function hasFeature(key) {
  if (!project.capabilities) return true;
  return Boolean(project.capabilities.features?.[key]);
}

export function hasPage(key) {
  if (!project.capabilities) return true;
  return Boolean(project.capabilities.pages?.some(page => page.key === key));
}
