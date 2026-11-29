// 统一的 API 请求入口。
// - JSON 请求自动带 Content-Type；FormData 交给浏览器生成 multipart 边界，不能手动指定。
// - 401 统一派发 wcs:unauthorized，由登录视图处理会话过期；所有上传都走这里，避免漏处理。
// - 错误对象带 status，便于调用方区分 404（正常空态）与真实失败。
export async function apiRequest(path, options = {}) {
  const isForm = typeof FormData !== 'undefined' && options.body instanceof FormData;
  const headers = {
    ...(isForm ? {} : { 'Content-Type': 'application/json' }),
    ...(options.headers || {})
  };
  const response = await fetch(path, {
    cache: 'no-store',
    credentials: 'same-origin',
    ...options,
    headers
  });
  if (!response.ok) {
    let detail = `请求失败 (${response.status})`;
    try { detail = (await response.json()).detail || detail; } catch (_) { /* non-JSON response */ }
    if (response.status === 401) window.dispatchEvent(new CustomEvent('wcs:unauthorized'));
    const error = new Error(detail);
    error.status = response.status;
    throw error;
  }
  return response.status === 204 ? null : response.json();
}
