<template>
  <div class="intg-page">
    <main>
      <div class="title-row">
        <div>
          <div class="eyebrow">Integration Hub</div>
          <h1>集成互联</h1>
          <p class="subtitle">统一管理数据库(MySQL / SQL Server / Oracle)与 Redis 的连接目标,配置后可即时测试连通性。</p>
        </div>
        <div class="readonly">密码仅服务端保存 · 接口不下发明文</div>
      </div>

      <div class="layout">
        <section class="card">
          <div class="card-head">
            <h2>{{ editingId ? '编辑集成连接' : '新增集成连接' }}</h2>
            <span class="mode-badge">{{ editingId ? '编辑' : '新增' }}</span>
          </div>
          <div class="card-body">
            <form @submit.prevent="save">
              <div class="form-grid">
                <div class="field full">
                  <label for="intgName">连接名称</label>
                  <input id="intgName" v-model.trim="form.name" maxlength="40" required autocomplete="off" placeholder="例如 WCS 业务库">
                </div>
                <div class="field">
                  <label for="intgType">类型</label>
                  <select id="intgType" v-model="form.type" @change="onTypeChange">
                    <option v-for="t in types" :key="t.id" :value="t.id">{{ t.label }}</option>
                  </select>
                </div>
                <div class="field">
                  <label for="intgPort">端口</label>
                  <input id="intgPort" v-model.number="form.port" type="number" min="1" max="65535" required>
                </div>
                <div class="field full">
                  <label for="intgHost">主机地址</label>
                  <input id="intgHost" v-model.trim="form.host" required autocomplete="off" placeholder="例如 192.0.2.10 或 db.example.test">
                </div>
                <div class="field" v-if="currentType?.requiresDatabase">
                  <label for="intgDatabase">{{ form.type === 'oracle' ? '服务名 / SID' : '数据库名' }}</label>
                  <div class="input-with-action">
                    <input id="intgDatabase" v-model.trim="form.database" required autocomplete="off" maxlength="128"
                      placeholder="可手输,或点右侧按钮获取">
                    <button v-if="supportsCatalog" class="icon-btn" type="button" :disabled="catalogLoading"
                      @click="fetchCatalog" :title="catalogButtonTitle" aria-label="连接后获取数据库列表">
                      <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M4 7h16M4 12h16M4 17h10"/><circle cx="18.5" cy="17" r="2.5"/></svg>
                    </button>
                  </div>
                  <select v-if="catalogOptions.length" v-model="form.database" class="catalog-select"
                    aria-label="从服务器获取的数据库中选择">
                    <option value="" disabled>从获取的数据库中选择…</option>
                    <option v-if="form.database && !catalogOptions.includes(form.database)" :value="form.database">
                      {{ form.database }}（当前填写）
                    </option>
                    <option v-for="name in catalogOptions" :key="name" :value="name">{{ name }}</option>
                  </select>
                  <small v-if="catalogMessage" class="field-note" :class="{ err: catalogError }">{{ catalogMessage }}</small>
                </div>
                <div class="field" v-else>
                  <label for="intgDatabase">逻辑库编号</label>
                  <input id="intgDatabase" v-model.trim="form.database" inputmode="numeric" placeholder="0-15,默认 0" autocomplete="off">
                </div>
                <div class="field">
                  <label for="intgUsername">用户名</label>
                  <input id="intgUsername" v-model.trim="form.username" autocomplete="off" maxlength="128"
                    :required="currentType?.requiresDatabase" :placeholder="form.type === 'redis' ? 'ACL 用户,可留空' : ''">
                </div>
                <div class="field">
                  <label for="intgPassword">密码</label>
                  <div class="input-with-action">
                    <input id="intgPassword" v-model="form.password" :type="showPassword ? 'text' : 'password'"
                      autocomplete="new-password" maxlength="256"
                      :placeholder="editingId && editingHasPassword ? '留空保持原密码' : (form.type === 'redis' ? '无认证可留空' : '')">
                    <button class="icon-btn" type="button" @click="showPassword = !showPassword"
                      :aria-label="showPassword ? '隐藏密码' : '显示密码'" :title="showPassword ? '隐藏密码' : '显示密码,核对输入是否正确'">
                      <svg v-if="!showPassword" viewBox="0 0 24 24" aria-hidden="true"><path d="M2 12s3.6-6.5 10-6.5S22 12 22 12s-3.6 6.5-10 6.5S2 12 2 12Z"/><circle cx="12" cy="12" r="2.8"/></svg>
                      <svg v-else viewBox="0 0 24 24" aria-hidden="true"><path d="M4 4l16 16M9.6 5.8A10.9 10.9 0 0 1 12 5.5c6.4 0 10 6.5 10 6.5a17 17 0 0 1-3.1 3.6M6.3 7.4A16.6 16.6 0 0 0 2 12s3.6 6.5 10 6.5c1.3 0 2.5-.3 3.5-.7"/><path d="M9.9 9.9a3 3 0 0 0 4.2 4.2"/></svg>
                    </button>
                  </div>
                </div>
                <div class="field full">
                  <label for="intgRemark">备注</label>
                  <input id="intgRemark" v-model.trim="form.remark" maxlength="200" autocomplete="off" placeholder="用途说明,可留空">
                </div>
                <label class="enabled-row full">
                  <input type="checkbox" v-model="form.enabled"><span>启用该连接</span>
                </label>
              </div>
              <div class="form-actions">
                <button class="primary" type="submit" :disabled="saving">{{ saving ? '保存中…' : '保存' }}</button>
                <button class="secondary" type="button" :disabled="testing" @click="testDraft">
                  {{ testing ? '测试中…' : '测试连接' }}
                </button>
                <button class="secondary" type="button" v-if="editingId" @click="resetForm">取消编辑</button>
              </div>
              <p v-if="draftTest" class="test-result" :class="{ ok: draftTest.success }">
                {{ draftTest.success ? '✓' : '✗' }} {{ draftTest.message }}<small>{{ draftTest.elapsedMs }} ms</small>
              </p>
            </form>
          </div>
        </section>

        <section class="card">
          <div class="card-head">
            <h2>连接目标</h2>
            <span>{{ items.length }} 条配置</span>
          </div>
          <div class="table-wrap">
            <table>
              <thead>
                <tr>
                  <th>名称</th><th>类型</th><th>地址</th><th>数据库 / 服务</th><th>用户名</th>
                  <th>密码</th><th>状态</th><th>测试结果</th><th style="text-align:right">操作</th>
                </tr>
              </thead>
              <tbody>
                <tr v-if="loading"><td colspan="9" class="empty">正在读取集成配置…</td></tr>
                <tr v-else-if="!items.length"><td colspan="9" class="empty">暂无集成连接,请在左侧新增。</td></tr>
                <tr v-for="item in items" :key="item.id">
                  <td><b>{{ item.name }}</b><small v-if="item.remark" class="remark">{{ item.remark }}</small></td>
                  <td><span class="type-chip" :data-type="item.type">{{ item.typeLabel }}</span></td>
                  <td class="mono">{{ item.host }}:{{ item.port }}</td>
                  <td class="mono">{{ item.database || '—' }}</td>
                  <td class="mono">{{ item.username || '—' }}</td>
                  <td>{{ item.hasPassword ? '••••••' : '—' }}</td>
                  <td><span class="badge" :class="item.enabled ? 'online' : 'offline'">{{ item.enabled ? '启用' : '停用' }}</span></td>
                  <td>
                    <span v-if="tests[item.id]" class="cell-test" :class="{ ok: tests[item.id].success }"
                      :title="tests[item.id].message">
                      {{ tests[item.id].success ? '✓ ' + tests[item.id].elapsedMs + ' ms' : '✗ 失败' }}
                    </span>
                    <span v-else class="hint">未测试</span>
                  </td>
                  <td class="ops">
                    <button type="button" :disabled="tests[item.id]?.running" @click="testSaved(item)">
                      {{ tests[item.id]?.running ? '…' : '测试' }}
                    </button>
                    <button type="button" @click="edit(item)">编辑</button>
                    <button type="button" class="danger" @click="remove(item)">删除</button>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>
          <div class="legend">
            <span><b>排查提示：</b>数据库放行对应端口(MySQL 3306 / SQL Server 1433 / Oracle 1521,Redis 6379),确认账号具备登录权限;Oracle 填服务名(Service Name)而非实例名。</span>
          </div>
        </section>
      </div>
    </main>
    <div class="toast" :class="{ show: toast }" role="status">{{ toast }}</div>
  </div>
</template>

<script setup>
import { computed, onMounted, reactive, ref, watch } from 'vue';
import { apiRequest } from '../api';
import { project } from '../store/project';

// 与 PLC 连接管理一致:配置按项目隔离,接口统一带 ?project= 参数。
const query = () => `?project=${encodeURIComponent(project.code)}`;

const types = ref([
  { id: 'mysql', label: 'MySQL', defaultPort: 3306, requiresDatabase: true, supportsCatalog: true },
  { id: 'sqlserver', label: 'SQL Server', defaultPort: 1433, requiresDatabase: true, supportsCatalog: true },
  { id: 'oracle', label: 'Oracle', defaultPort: 1521, requiresDatabase: true, supportsCatalog: true },
  { id: 'redis', label: 'Redis', defaultPort: 6379, requiresDatabase: false, supportsCatalog: false }
]);

const blank = () => ({
  name: '', type: 'mysql', host: '', port: 3306,
  database: '', username: '', password: '', enabled: true, remark: ''
});

const items = ref([]);
const tests = reactive({});
const loading = ref(true);
const saving = ref(false);
const testing = ref(false);
const editingId = ref('');
const editingHasPassword = ref(false);
const draftTest = ref(null);
const toast = ref('');
const form = reactive(blank());

// 密码眼睛:仅切换草稿输入框的显隐,编辑态不会(也无法)回显已保存的密码。
const showPassword = ref(false);
// 连接后获取的数据库/服务名列表:仅对当前草稿有效,连接参数一变即失效。
const catalogOptions = ref([]);
const catalogLoading = ref(false);
const catalogMessage = ref('');
const catalogError = ref(false);

const currentType = computed(() => types.value.find(t => t.id === form.type));
const supportsCatalog = computed(() => Boolean(currentType.value?.supportsCatalog));
const catalogButtonTitle = computed(() => form.type === 'oracle'
  ? '填写任一可连接的服务名 / SID 后,获取该实例注册的服务列表'
  : '填写主机、端口、用户名、密码后,连接服务器获取数据库列表');

let toastTimer = 0;
function showToast(message) {
  toast.value = message;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { toast.value = ''; }, 2600);
}

function onTypeChange() {
  form.port = currentType.value?.defaultPort || form.port;
  draftTest.value = null;
}

function clearCatalog() {
  catalogOptions.value = [];
  catalogMessage.value = '';
  catalogError.value = false;
}

// 列表只对当前连接参数有效:任何一项改动都让旧列表失效,避免选到别的实例上的库。
watch(() => [form.type, form.host, form.port, form.username, form.password], clearCatalog);

// 连接服务器枚举数据库/服务名:草稿显式带密码;编辑态留空密码时用已保存的密码探测。
async function fetchCatalog() {
  if (catalogLoading.value) return;
  catalogLoading.value = true;
  catalogMessage.value = '';
  catalogError.value = false;
  try {
    const body = JSON.stringify(payload());
    const savedPassword = Boolean(editingId.value) && !form.password;
    const url = savedPassword
      ? `/api/integrations/${encodeURIComponent(editingId.value)}/databases${query()}`
      : `/api/integrations/databases${query()}`;
    const result = await apiRequest(url, { method: 'POST', body });
    catalogOptions.value = Array.isArray(result?.databases) ? result.databases : [];
    catalogMessage.value = result?.message || (catalogOptions.value.length
      ? `已获取 ${catalogOptions.value.length} 个数据库。` : '未获取到数据库。');
    catalogError.value = result?.success === false;
  } catch (error) {
    catalogOptions.value = [];
    catalogMessage.value = error.message;
    catalogError.value = true;
  } finally {
    catalogLoading.value = false;
  }
}

async function load() {
  loading.value = true;
  try {
    items.value = await apiRequest(`/api/integrations${query()}`);
    const declared = await apiRequest('/api/integrations/types');
    if (Array.isArray(declared) && declared.length) types.value = declared;
  } catch (error) {
    showToast(error.message);
  } finally {
    loading.value = false;
  }
}

function payload() {
  return {
    name: form.name, type: form.type, host: form.host, port: form.port,
    database: form.database, username: form.username, enabled: form.enabled,
    remark: form.remark,
    // 密码:留空表示新增为空/更新保持原值,由服务端区分。
    ...(form.password ? { password: form.password } : {})
  };
}

async function save() {
  saving.value = true;
  try {
    if (editingId.value) {
      await apiRequest(`/api/integrations/${editingId.value}${query()}`,
        { method: 'PUT', body: JSON.stringify(payload()) });
      showToast('已保存修改');
    } else {
      await apiRequest(`/api/integrations${query()}`,
        { method: 'POST', body: JSON.stringify(payload()) });
      showToast('已新增集成连接');
    }
    resetForm();
    await load();
  } catch (error) {
    showToast(error.message);
  } finally {
    saving.value = false;
  }
}

function edit(item) {
  editingId.value = item.id;
  editingHasPassword.value = item.hasPassword;
  Object.assign(form, {
    name: item.name, type: item.type, host: item.host, port: item.port,
    database: item.database, username: item.username, password: '',
    enabled: item.enabled, remark: item.remark
  });
  draftTest.value = null;
  showPassword.value = false;
  clearCatalog();
  scrollToForm();
}

function scrollToForm() {
  // 工程页内容在 .workbench-view 里滚动,window.scrollTo 无效。
  document.querySelector('.workbench-view')?.scrollTo({ top: 0, behavior: 'smooth' });
}

function resetForm() {
  editingId.value = '';
  editingHasPassword.value = false;
  Object.assign(form, blank());
  draftTest.value = null;
  showPassword.value = false;
  clearCatalog();
}

async function remove(item) {
  if (!window.confirm(`确定删除「${item.name}」吗?删除后使用该连接的业务将不可用。`)) return;
  try {
    await apiRequest(`/api/integrations/${item.id}${query()}`, { method: 'DELETE' });
    delete tests[item.id];
    if (editingId.value === item.id) resetForm();
    showToast('已删除');
    await load();
  } catch (error) {
    showToast(error.message);
  }
}

async function testDraft() {
  testing.value = true;
  draftTest.value = null;
  try {
    draftTest.value = await apiRequest(`/api/integrations/test${query()}`,
      { method: 'POST', body: JSON.stringify(payload()) });
  } catch (error) {
    draftTest.value = { success: false, message: error.message, elapsedMs: 0 };
  } finally {
    testing.value = false;
  }
}

async function testSaved(item) {
  tests[item.id] = { running: true };
  try {
    tests[item.id] = await apiRequest(`/api/integrations/${item.id}/test${query()}`, { method: 'POST' });
  } catch (error) {
    tests[item.id] = { success: false, message: error.message, elapsedMs: 0 };
  }
}

onMounted(load);
</script>

<style scoped>
/* 页面基调与设备连接页一致:浅色卡片、#247d91 主题色;样式自包含,不依赖 assets/css。 */
.intg-page { min-height: calc(100vh - 64px); background: #f3f6f8; color: #29414d; font-family: system-ui, 'Microsoft YaHei', sans-serif; }
.intg-page main { max-width: 1440px; margin: 0 auto; padding: 22px 24px 40px; }
.title-row { display: flex; justify-content: space-between; align-items: flex-end; gap: 16px; margin-bottom: 18px; flex-wrap: wrap; }
.eyebrow { font-size: 11px; letter-spacing: .14em; text-transform: uppercase; color: #247d91; font-weight: 600; }
h1 { margin: 4px 0 6px; font-size: 24px; }
.subtitle { margin: 0; color: #5d7683; font-size: 13px; }
.readonly { font-size: 12px; color: #247d91; background: #e3f2f5; border: 1px solid #bcdde4; padding: 6px 12px; border-radius: 999px; white-space: nowrap; }
.layout { display: grid; grid-template-columns: minmax(340px, 420px) 1fr; gap: 18px; align-items: start; }
@media (max-width: 1080px) { .layout { grid-template-columns: 1fr; } }
.card { background: #fff; border: 1px solid #d8e1e5; border-radius: 10px; overflow: hidden; }
.card-head { display: flex; justify-content: space-between; align-items: center; padding: 14px 18px; border-bottom: 1px solid #e5ecef; }
.card-head h2 { margin: 0; font-size: 16px; }
.card-head span { font-size: 12px; color: #7a8f99; }
.mode-badge { background: #e3f2f5; color: #247d91; padding: 3px 10px; border-radius: 999px; font-weight: 600; }
.card-body { padding: 18px; }
.form-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 12px 14px; }
.field { display: flex; flex-direction: column; gap: 5px; }
.field.full, .enabled-row.full { grid-column: 1 / -1; }
.field label { font-size: 12px; font-weight: 600; color: #405862; }
.field input, .field select { padding: 8px 10px; border: 1px solid #c8d5da; border-radius: 6px; font-size: 13px; font-family: inherit; background: #fbfdfe; color: inherit; }
.field input:focus, .field select:focus { outline: 2px solid #247d9133; border-color: #247d91; }
/* 输入框 + 行内小按钮(获取数据库 / 显示密码):按钮不挤占输入宽度。 */
.input-with-action { display: flex; gap: 6px; align-items: stretch; }
.input-with-action > input { flex: 1; min-width: 0; }
.icon-btn { flex: 0 0 36px; display: inline-flex; align-items: center; justify-content: center; padding: 0;
  border: 1px solid #c8d5da; border-radius: 6px; background: #fbfdfe; color: #5d7683; cursor: pointer; }
.icon-btn:hover:not(:disabled) { border-color: #247d91; color: #247d91; background: #e3f2f5; }
.icon-btn:disabled { opacity: .55; cursor: progress; }
.icon-btn svg { width: 17px; height: 17px; fill: none; stroke: currentColor; stroke-width: 1.7; stroke-linecap: round; stroke-linejoin: round; }
.catalog-select { width: 100%; margin-top: 2px; border-color: #a9cfd9; background: #f2fafc; }
.field-note { font-size: 11px; line-height: 1.5; color: #2c7a44; }
.field-note.err { color: #b14040; }
.enabled-row { display: flex; align-items: center; gap: 8px; font-size: 13px; color: #405862; }
.form-actions { display: flex; gap: 10px; margin-top: 16px; }
button { font-family: inherit; cursor: pointer; }
.primary { background: #247d91; color: #fff; border: none; padding: 9px 22px; border-radius: 6px; font-size: 13px; font-weight: 600; }
.primary:disabled { opacity: .6; cursor: default; }
.secondary { background: #fff; color: #247d91; border: 1px solid #247d91; padding: 9px 16px; border-radius: 6px; font-size: 13px; }
.test-result { margin: 12px 0 0; padding: 10px 12px; border-radius: 6px; font-size: 12px; background: #fdecec; color: #b14040; display: flex; gap: 8px; align-items: baseline; flex-wrap: wrap; }
.test-result.ok { background: #e8f6ec; color: #2c7a44; }
.test-result small { margin-left: auto; opacity: .75; }
.table-wrap { overflow-x: auto; }
table { width: 100%; border-collapse: collapse; font-size: 13px; }
th, td { text-align: left; padding: 10px 12px; border-bottom: 1px solid #edf2f4; vertical-align: top; }
th { font-size: 12px; color: #7a8f99; font-weight: 600; white-space: nowrap; }
.empty { text-align: center; color: #8fa2ab; padding: 28px 0; }
.mono { font-family: 'Cascadia Code', Consolas, monospace; font-size: 12px; }
.remark { display: block; color: #8fa2ab; font-weight: 400; margin-top: 2px; }
.type-chip { display: inline-block; padding: 3px 10px; border-radius: 999px; font-size: 12px; font-weight: 600; background: #eef3f5; color: #405862; white-space: nowrap; }
.type-chip[data-type='mysql'] { background: #e6f0fb; color: #2060a8; }
.type-chip[data-type='sqlserver'] { background: #fdeee6; color: #b0541e; }
.type-chip[data-type='oracle'] { background: #fdeaea; color: #b03030; }
.type-chip[data-type='redis'] { background: #efe8fb; color: #6a3fb5; }
.badge { display: inline-block; padding: 3px 10px; border-radius: 999px; font-size: 12px; }
.badge.online { background: #e8f6ec; color: #2c7a44; }
.badge.offline { background: #f1f4f5; color: #8fa2ab; }
.cell-test { font-size: 12px; color: #b14040; white-space: nowrap; }
.cell-test.ok { color: #2c7a44; }
.hint { font-size: 12px; color: #a5b6bd; }
.ops { text-align: right; white-space: nowrap; }
.ops button { background: none; border: 1px solid #c8d5da; border-radius: 5px; padding: 4px 10px; font-size: 12px; color: #405862; margin-left: 6px; }
.ops button:hover { border-color: #247d91; color: #247d91; }
.ops button.danger:hover { border-color: #b14040; color: #b14040; }
.legend { padding: 12px 18px; border-top: 1px solid #edf2f4; font-size: 12px; color: #7a8f99; }
.toast { position: fixed; left: 50%; bottom: 28px; transform: translateX(-50%) translateY(20px); background: #29414d; color: #fff; padding: 10px 20px; border-radius: 8px; font-size: 13px; opacity: 0; pointer-events: none; transition: all .25s ease; z-index: 60; }
.toast.show { opacity: 1; transform: translateX(-50%) translateY(0); }
</style>
