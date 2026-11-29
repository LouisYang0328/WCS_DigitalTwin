// 定制页面约定目录:web/src/projects/{项目编码}/pages/{Key}.vue。
// 构建时经 Vite glob 全部进 bundle(懒加载 chunk),运行时按项目编码 + 页键解析,
// 与服务端 capabilities 下发的 theme.customPages 声明一一对应。
const modules = import.meta.glob('./projects/*/pages/*.vue');

export function resolveCustomPage(code, key) {
  if (!/^[a-z0-9][a-z0-9-]{0,31}$/.test(code || '') || !/^[A-Z][A-Za-z0-9]{0,31}$/.test(key || '')) return null;
  return modules[`./projects/${code}/pages/${key}.vue`] || null;
}
