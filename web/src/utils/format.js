// 建模工作台与项目管理页共用的纯展示函数。
// 只做格式化/映射，不依赖 Vue 状态，便于单测与复用。
const INVALID_DATE = 'Invalid Date';

export function formatTime(value) {
  if (!value) return '-';
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return String(value);
  const text = date.toLocaleString('zh-CN', { hour12: false });
  return text === INVALID_DATE ? String(value) : text;
}

export function formatSize(bytes) {
  const size = Number(bytes);
  if (!Number.isFinite(size) || size < 0) return '-';
  if (size >= 1048576) return `${(size / 1048576).toFixed(1)} MB`;
  if (size >= 1024) return `${(size / 1024).toFixed(0)} KB`;
  return `${size} B`;
}

export function prettyJson(value) {
  try { return JSON.stringify(value, null, 2); } catch (_) { return String(value); }
}

export function fileExtension(name) {
  return String(name || '').split('.').pop().toUpperCase();
}

// 状态 → 徽标配色。建模页的作业/质量/版本/绑定状态统一走这里。
export function statusTone(status) {
  if (['succeeded', 'pass', 'published', 'confirmed'].includes(status)) return 'ok';
  if (['failed', 'fail', 'blocking', 'conflict'].includes(status)) return 'bad';
  if (['warning', 'waiting_input', 'draft', 'running'].includes(status)) return 'warn';
  return '';
}
