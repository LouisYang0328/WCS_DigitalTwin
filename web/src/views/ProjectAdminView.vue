<template>
  <div class="admin-page">
    <main>
      <div class="title-row">
        <div>
          <div class="eyebrow">Project Administration</div>
          <h1>项目管理</h1>
          <p class="subtitle">新建与维护项目,配置库区 + 楼层建模结构,管理项目 CAD 图纸。</p>
        </div>
      </div>

      <div class="tabs">
        <button v-for="tab in tabs" :key="tab.key" type="button" :class="{ on: activeTab === tab.key }"
          @click="switchTab(tab.key)">{{ tab.label }}</button>
      </div>

      <!-- ============ 项目列表 / 新建 / 编辑 ============ -->
      <div v-show="activeTab === 'projects'" class="layout">
        <section class="card">
          <div class="card-head">
            <h2>{{ editingCode ? '编辑项目' : '新建项目' }}</h2>
            <span class="mode-badge">{{ editingCode ? '编辑' : '新增' }}</span>
          </div>
          <div class="card-body">
            <form @submit.prevent="saveProject">
              <div class="form-grid">
                <div class="field">
                  <label for="pCode">项目编码</label>
                  <input id="pCode" v-model.trim="projectForm.code" :disabled="!!editingCode" required
                    placeholder="例如 wh-east" autocomplete="off" maxlength="32">
                  <span class="hint">2–32 位小写字母、数字或横线,创建后不可改。</span>
                </div>
                <div class="field">
                  <label for="pName">项目名称</label>
                  <input id="pName" v-model.trim="projectForm.name" required maxlength="60" autocomplete="off">
                </div>
                <div class="field">
                  <label for="pCustomer">客户</label>
                  <input id="pCustomer" v-model.trim="projectForm.customer" maxlength="60" autocomplete="off">
                </div>
                <div class="field">
                  <label for="pTemplate">模板</label>
                  <select id="pTemplate" v-model="projectForm.template">
                    <option v-for="tpl in templates" :key="tpl.code" :value="tpl.code">{{ tpl.name }}({{ tpl.code }})</option>
                  </select>
                </div>
                <div class="field full">
                  <label>功能点</label>
                  <div class="feature-row">
                    <label v-for="feature in featureDefs" :key="feature.key" class="feature-chip"
                      :class="{ locked: feature.locked }">
                      <input type="checkbox" v-model="projectForm.features[feature.key]" :disabled="feature.locked">
                      <span>{{ feature.label }}</span>
                    </label>
                  </div>
                  <span class="hint">三维现场是项目落地页,保持开启;模拟器仅 Workbench 模式实际生效。</span>
                </div>
                <label v-if="editingCode && editingCode !== 'default'" class="enabled-row full">
                  <input type="checkbox" v-model="projectForm.active"><span>启用该项目(停用后页面与接口不可用)</span>
                </label>
              </div>
              <div class="form-actions">
                <button class="primary" type="submit" :disabled="savingProject">{{ savingProject ? '保存中…' : '保存项目' }}</button>
                <button class="secondary" type="button" v-if="editingCode" @click="resetProjectForm">取消编辑</button>
              </div>
            </form>
          </div>
        </section>

        <section class="card">
          <div class="card-head"><h2>项目列表</h2><span>{{ projects.length }} 个项目</span></div>
          <div class="table-wrap">
            <table>
              <thead><tr><th>编码</th><th>名称</th><th>客户</th><th>模板</th><th>状态</th><th style="text-align:right">操作</th></tr></thead>
              <tbody>
                <tr v-if="!projects.length"><td colspan="6" class="empty">正在读取项目…</td></tr>
                <tr v-for="item in projects" :key="item.code" :class="{ inactive: !item.active }">
                  <td class="mono">{{ item.code }}</td>
                  <td><b>{{ item.name }}</b></td>
                  <td>{{ item.customer || '—' }}</td>
                  <td class="mono">{{ item.template || '—' }}</td>
                  <td><span class="badge" :class="item.active ? 'online' : 'offline'">{{ item.active ? '启用' : '停用' }}</span></td>
                  <td class="ops">
                    <button type="button" @click="editProject(item)">编辑</button>
                    <a class="open-link" :href="`/p/${item.code}`" target="_blank" rel="noopener">打开</a>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>
          <div class="legend"><span><b>提示：</b>项目创建后自动种子看板配置;建模与图纸请在对应页签按项目维护。</span></div>
        </section>
      </div>

      <!-- ============ 建模配置 ============ -->
      <div v-show="activeTab === 'model'">
        <section class="card">
          <div class="card-head">
            <h2>建模配置 · 楼层与库区</h2>
            <select class="project-pick" v-model="modelProject" @change="loadModel">
              <option v-for="item in projects" :key="item.code" :value="item.code">{{ item.name }}({{ item.code }})</option>
            </select>
          </div>
          <div class="card-body" v-if="model">
            <div class="model-columns">
              <div class="model-col">
                <div class="section-label"><b>楼层</b><span>{{ model.floors.length }} 层</span>
                  <button class="add-block" type="button" @click="addFloor">+ 添加楼层</button>
                </div>
                <div v-for="(floor, index) in model.floors" :key="index" class="row-item">
                  <input class="level" type="number" v-model.number="floor.level" min="-5" max="200" title="楼层编号(地下用负数)">
                  <input class="grow" v-model.trim="floor.name" placeholder="名称,如 一层 / B1" maxlength="40">
                  <button class="row-del" type="button" title="删除楼层" @click="removeFloor(index)">×</button>
                </div>
                <p class="hint">楼层编号全局唯一,库区按编号引用;地下层用负数(如 -1)。</p>
              </div>
              <div class="model-col">
                <div class="section-label"><b>库区</b><span>{{ model.zones.length }} 个</span>
                  <button class="add-block" type="button" @click="addZone">+ 添加库区</button>
                </div>
                <div v-for="(zone, index) in model.zones" :key="index" class="zone-item">
                  <div class="row-item">
                    <input class="zone-key" v-model.trim="zone.key" placeholder="标识,如 a-zone" maxlength="32">
                    <input class="grow" v-model.trim="zone.name" placeholder="名称,如 A 库区" maxlength="40">
                    <button class="row-del" type="button" title="删除库区" @click="removeZone(index)">×</button>
                  </div>
                  <div class="zone-floors">
                    <label v-for="floor in model.floors" :key="floor.level" class="feature-chip">
                      <input type="checkbox" :checked="zone.floors.includes(floor.level)"
                        @change="toggleZoneFloor(zone, floor.level)">
                      <span>{{ floor.name || floor.level + 'F' }}</span>
                    </label>
                  </div>
                  <input class="zone-desc" v-model.trim="zone.description" placeholder="说明(可选,如巷道范围 / 设备组)" maxlength="200">
                </div>
                <p v-if="!model.zones.length" class="hint">暂无库区;库区用于按区域组织看板与页面展示。</p>
              </div>
            </div>
            <div class="form-actions">
              <button class="primary" type="button" :disabled="savingModel" @click="saveModel">
                {{ savingModel ? '保存中…' : '保存建模结构' }}
              </button>
            </div>
          </div>
          <div class="card-body" v-else><p class="hint">正在读取建模配置…</p></div>
        </section>
      </div>

      <!-- ============ CAD 图纸 ============ -->
      <div v-show="activeTab === 'cad'">
        <section class="card">
          <div class="card-head">
            <h2>CAD 图纸</h2>
            <select class="project-pick" v-model="cadProject" @change="loadCad">
              <option v-for="item in projects" :key="item.code" :value="item.code">{{ item.name }}({{ item.code }})</option>
            </select>
          </div>
          <div class="card-body upload-bar">
            <label class="file-pick" :class="{ drag: dragging }"
              @dragover.prevent="dragging = true" @dragleave.prevent="dragging = false" @drop.prevent="onDrop">
              <input type="file" ref="fileInput" accept=".dwg,.dxf,.pdf,.png,.jpg,.jpeg" @change="onPick" hidden>
              <b>{{ pickedFile ? pickedFile.name : '点击选择或拖入图纸文件' }}</b>
              <span>dwg / dxf / pdf / png / jpg,单个不超过 50 MB</span>
            </label>
            <button class="primary" type="button" :disabled="!pickedFile || uploading" @click="upload">
              {{ uploading ? '上传中…' : '上传' }}
            </button>
          </div>
          <div class="table-wrap">
            <table>
              <thead><tr><th>图纸</th><th>格式</th><th>大小</th><th>上传人</th><th>上传时间</th><th style="text-align:right">操作</th></tr></thead>
              <tbody>
                <tr v-if="!cadFiles.length"><td colspan="6" class="empty">暂无图纸,请先上传。</td></tr>
                <tr v-for="file in cadFiles" :key="file.file">
                  <td><b>{{ file.displayName }}</b></td>
                  <td><span class="type-chip" :data-ext="extOf(file.file)">{{ extOf(file.file) }}</span></td>
                  <td>{{ formatSize(file.size) }}</td>
                  <td>{{ file.uploadedBy }}</td>
                  <td>{{ formatTime(file.uploadedAt) }}</td>
                  <td class="ops">
                    <a v-if="file.previewable" class="open-link" :href="cadUrl(file)" target="_blank" rel="noopener">预览</a>
                    <a class="open-link" :href="cadUrl(file)" :download="file.displayName">下载</a>
                    <button type="button" class="danger" @click="removeCad(file)">删除</button>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>
          <div class="legend"><span><b>说明：</b>PDF 与图片可直接预览;dwg / dxf 请下载后用 CAD 软件打开。图纸经登录鉴权访问,不对外公开。</span></div>
        </section>
      </div>
    </main>
    <div class="toast" :class="{ show: toast }" role="status">{{ toast }}</div>
  </div>
</template>

<script setup>
import { onMounted, reactive, ref } from 'vue';
import { apiRequest } from '../api';
import { project } from '../store/project';

const tabs = [
  { key: 'projects', label: '项目列表' },
  { key: 'model', label: '建模配置' },
  { key: 'cad', label: 'CAD 图纸' }
];
// 功能点元数据来自服务端注册表(/api/projects/features),下面的兜底只在接口失败时使用。
const featureDefs = ref([
  { key: 'twin', label: '三维现场', default: true, locked: true },
  { key: 'dashboard', label: '数据看板', default: true, locked: false },
  { key: 'devices', label: '设备连接', default: true, locked: false },
  { key: 'simulator', label: '模拟 PLC', default: true, locked: false }
]);
const blankFeatures = () =>
  Object.fromEntries(featureDefs.value.map(item => [item.key, item.default !== false]));

const activeTab = ref('projects');
const projects = ref([]);
const templates = ref([]);
const toast = ref('');

const blankProject = () => ({
  code: '', name: '', customer: '', template: 'asrs-standard@1', active: true,
  features: blankFeatures()
});
const projectForm = reactive(blankProject());
const editingCode = ref('');
const savingProject = ref(false);

const modelProject = ref(project.code || 'default');
const model = ref(null);
const savingModel = ref(false);

const cadProject = ref(project.code || 'default');
const cadFiles = ref([]);
const pickedFile = ref(null);
const uploading = ref(false);
const dragging = ref(false);
const fileInput = ref(null);

let toastTimer = 0;
function showToast(message) {
  toast.value = message;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { toast.value = ''; }, 2600);
}

function switchTab(tab) {
  activeTab.value = tab;
  if (tab === 'model' && !model.value) loadModel();
  if (tab === 'cad') loadCad();
}

async function loadProjects() {
  try {
    projects.value = await apiRequest('/api/projects');
    if (!projects.value.some(item => item.code === modelProject.value)) {
      modelProject.value = projects.value[0]?.code || 'default';
    }
    if (!projects.value.some(item => item.code === cadProject.value)) {
      cadProject.value = projects.value[0]?.code || 'default';
    }
  } catch (error) { showToast(error.message); }
}

async function loadTemplates() {
  try { templates.value = await apiRequest('/api/templates'); } catch (_) { /* 模板下拉保留默认 */ }
}

async function loadFeatureCatalog() {
  try {
    const catalog = await apiRequest('/api/projects/features');
    if (!Array.isArray(catalog) || !catalog.length) return;
    featureDefs.value = catalog;
    // 未进入编辑态时按注册表刷新默认勾选,新增功能点后表单不会缺键。
    if (!editingCode.value) projectForm.features = blankFeatures();
  } catch (_) { /* 保留内置兜底 */ }
}

function editProject(item) {
  editingCode.value = item.code;
  Object.assign(projectForm, { ...blankProject(), code: item.code, name: item.name,
    customer: item.customer, template: item.template || 'asrs-standard@1', active: item.active });
  // 功能点从 capabilities 读取(含模板合并后的最终值)。
  apiRequest(`/api/projects/${encodeURIComponent(item.code)}/capabilities`)
    .then(caps => { if (caps?.features) Object.assign(projectForm.features, caps.features); })
    .catch(() => {});
  window.scrollTo({ top: 0, behavior: 'smooth' });
}

function resetProjectForm() {
  editingCode.value = '';
  Object.assign(projectForm, blankProject());
}

async function saveProject() {
  savingProject.value = true;
  try {
    const body = {
      name: projectForm.name, customer: projectForm.customer,
      template: projectForm.template, features: { ...projectForm.features }
    };
    if (editingCode.value) {
      await apiRequest(`/api/projects/${encodeURIComponent(editingCode.value)}`,
        { method: 'PUT', body: JSON.stringify({ ...body, active: projectForm.active }) });
      showToast('项目已更新');
    } else {
      await apiRequest('/api/projects', { method: 'POST', body: JSON.stringify({ ...body, code: projectForm.code.toLowerCase() }) });
      showToast('项目已创建');
    }
    resetProjectForm();
    await loadProjects();
  } catch (error) { showToast(error.message); }
  finally { savingProject.value = false; }
}

/* ---------- 建模 ---------- */
async function loadModel() {
  model.value = null;
  try {
    model.value = await apiRequest(`/api/projects/${encodeURIComponent(modelProject.value)}/model`);
  } catch (error) { showToast(error.message); }
}

function addFloor() {
  const used = model.value.floors.map(floor => floor.level);
  let level = 1;
  while (used.includes(level)) level += 1;
  model.value.floors.push({ level, name: `${level} 层` });
}
function removeFloor(index) {
  const level = model.value.floors[index].level;
  model.value.floors.splice(index, 1);
  model.value.zones.forEach(zone => { zone.floors = zone.floors.filter(item => item !== level); });
}
function addZone() {
  model.value.zones.push({ key: '', name: '', floors: model.value.floors.map(floor => floor.level), description: '' });
}
function removeZone(index) { model.value.zones.splice(index, 1); }
function toggleZoneFloor(zone, level) {
  const at = zone.floors.indexOf(level);
  if (at >= 0) zone.floors.splice(at, 1); else zone.floors.push(level);
}

async function saveModel() {
  savingModel.value = true;
  try {
    model.value = await apiRequest(`/api/projects/${encodeURIComponent(modelProject.value)}/model`,
      { method: 'PUT', body: JSON.stringify(model.value) });
    showToast('建模结构已保存');
  } catch (error) { showToast(error.message); }
  finally { savingModel.value = false; }
}

/* ---------- CAD 图纸 ---------- */
function onPick(event) { pickedFile.value = event.target.files[0] || null; }
function onDrop(event) {
  dragging.value = false;
  const file = event.dataTransfer?.files?.[0];
  if (file) pickedFile.value = file;
}

async function loadCad() {
  try { cadFiles.value = await apiRequest(`/api/projects/${encodeURIComponent(cadProject.value)}/cad`); }
  catch (error) { showToast(error.message); }
}

async function upload() {
  if (!pickedFile.value) return;
  uploading.value = true;
  try {
    const body = new FormData();
    body.append('file', pickedFile.value);
    const response = await fetch(`/api/projects/${encodeURIComponent(cadProject.value)}/cad`,
      { method: 'POST', body, credentials: 'same-origin' });
    if (!response.ok) {
      if (response.status === 401) window.dispatchEvent(new CustomEvent('wcs:unauthorized'));
      let detail = `上传失败 (${response.status})`;
      try { detail = (await response.json()).detail || detail; } catch (_) { /* non-JSON */ }
      throw new Error(detail);
    }
    showToast('图纸已上传');
    pickedFile.value = null;
    if (fileInput.value) fileInput.value.value = '';
    await loadCad();
  } catch (error) { showToast(error.message); }
  finally { uploading.value = false; }
}

async function removeCad(file) {
  if (!window.confirm(`确定删除图纸「${file.displayName}」吗?`)) return;
  try {
    await apiRequest(`/api/projects/${encodeURIComponent(cadProject.value)}/cad/${encodeURIComponent(file.file)}`,
      { method: 'DELETE' });
    showToast('图纸已删除');
    await loadCad();
  } catch (error) { showToast(error.message); }
}

function cadUrl(file) {
  return `/api/projects/${encodeURIComponent(cadProject.value)}/cad/${encodeURIComponent(file.file)}/content`;
}
function extOf(name) { return (name.split('.').pop() || '').toUpperCase(); }
function formatSize(bytes) {
  if (bytes >= 1048576) return (bytes / 1048576).toFixed(1) + ' MB';
  if (bytes >= 1024) return (bytes / 1024).toFixed(0) + ' KB';
  return bytes + ' B';
}
function formatTime(iso) { return new Date(iso).toLocaleString('zh-CN', { hour12: false }); }

onMounted(async () => {
  await loadFeatureCatalog();
  await loadProjects();
  loadTemplates();
});
</script>

<style scoped>
.admin-page { min-height: calc(100vh - 64px); background: #f3f6f8; color: #29414d; font-family: system-ui, 'Microsoft YaHei', sans-serif; }
.admin-page main { max-width: 1440px; margin: 0 auto; padding: 22px 24px 40px; }
.title-row { margin-bottom: 14px; }
.eyebrow { font-size: 11px; letter-spacing: .14em; text-transform: uppercase; color: #247d91; font-weight: 600; }
h1 { margin: 4px 0 6px; font-size: 24px; }
.subtitle { margin: 0; color: #5d7683; font-size: 13px; }
.tabs { display: flex; gap: 6px; margin-bottom: 16px; border-bottom: 1px solid #d8e1e5; }
.tabs button { background: none; border: none; border-bottom: 2px solid transparent; padding: 9px 18px; font-size: 14px; color: #5d7683; cursor: pointer; font-family: inherit; }
.tabs button.on { color: #247d91; border-bottom-color: #247d91; font-weight: 600; }
.layout { display: grid; grid-template-columns: minmax(340px, 430px) 1fr; gap: 18px; align-items: start; }
@media (max-width: 1080px) { .layout { grid-template-columns: 1fr; } }
.card { background: #fff; border: 1px solid #d8e1e5; border-radius: 10px; overflow: hidden; }
.card-head { display: flex; justify-content: space-between; align-items: center; gap: 12px; padding: 14px 18px; border-bottom: 1px solid #e5ecef; }
.card-head h2 { margin: 0; font-size: 16px; }
.card-head span { font-size: 12px; color: #7a8f99; }
.mode-badge { background: #e3f2f5; color: #247d91; padding: 3px 10px; border-radius: 999px; font-weight: 600; font-size: 12px; }
.card-body { padding: 18px; }
.project-pick { padding: 6px 10px; border: 1px solid #c8d5da; border-radius: 6px; font-size: 13px; font-family: inherit; background: #fbfdfe; color: inherit; max-width: 260px; }
.form-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 12px 14px; }
.field { display: flex; flex-direction: column; gap: 5px; }
.field.full, .enabled-row.full { grid-column: 1 / -1; }
.field label { font-size: 12px; font-weight: 600; color: #405862; }
.field input, .field select { padding: 8px 10px; border: 1px solid #c8d5da; border-radius: 6px; font-size: 13px; font-family: inherit; background: #fbfdfe; color: inherit; }
.field input:focus, .field select:focus { outline: 2px solid #247d9133; border-color: #247d91; }
.field input:disabled { background: #eef3f5; color: #7a8f99; }
.hint { font-size: 12px; color: #a5b6bd; }
.feature-row, .zone-floors { display: flex; flex-wrap: wrap; gap: 8px; }
.feature-chip { display: inline-flex; align-items: center; gap: 5px; font-size: 12px; color: #405862; background: #eef3f5; border-radius: 999px; padding: 4px 12px; }
.feature-chip.locked { opacity: .65; }
.enabled-row { display: flex; align-items: center; gap: 8px; font-size: 13px; color: #405862; }
.form-actions { display: flex; gap: 10px; margin-top: 16px; }
button { font-family: inherit; cursor: pointer; }
.primary { background: #247d91; color: #fff; border: none; padding: 9px 22px; border-radius: 6px; font-size: 13px; font-weight: 600; }
.primary:disabled { opacity: .6; cursor: default; }
.secondary { background: #fff; color: #247d91; border: 1px solid #247d91; padding: 9px 16px; border-radius: 6px; font-size: 13px; }
.table-wrap { overflow-x: auto; }
table { width: 100%; border-collapse: collapse; font-size: 13px; }
th, td { text-align: left; padding: 10px 12px; border-bottom: 1px solid #edf2f4; vertical-align: middle; }
th { font-size: 12px; color: #7a8f99; font-weight: 600; white-space: nowrap; }
tr.inactive td { opacity: .55; }
.empty { text-align: center; color: #8fa2ab; padding: 28px 0; }
.mono { font-family: 'Cascadia Code', Consolas, monospace; font-size: 12px; }
.badge { display: inline-block; padding: 3px 10px; border-radius: 999px; font-size: 12px; }
.badge.online { background: #e8f6ec; color: #2c7a44; }
.badge.offline { background: #f1f4f5; color: #8fa2ab; }
.type-chip { display: inline-block; padding: 3px 10px; border-radius: 999px; font-size: 11px; font-weight: 700; background: #eef3f5; color: #405862; }
.type-chip[data-ext='DWG'], .type-chip[data-ext='DXF'] { background: #e6f0fb; color: #2060a8; }
.type-chip[data-ext='PDF'] { background: #fdeaea; color: #b03030; }
.ops { text-align: right; white-space: nowrap; }
.ops button { background: none; border: 1px solid #c8d5da; border-radius: 5px; padding: 4px 10px; font-size: 12px; color: #405862; margin-left: 6px; }
.ops button:hover { border-color: #247d91; color: #247d91; }
.ops button.danger:hover { border-color: #b14040; color: #b14040; }
.open-link { display: inline-block; margin-left: 6px; font-size: 12px; color: #247d91; text-decoration: none; border: 1px solid #c8d5da; border-radius: 5px; padding: 4px 10px; }
.open-link:hover { border-color: #247d91; }
.legend { padding: 12px 18px; border-top: 1px solid #edf2f4; font-size: 12px; color: #7a8f99; }
.model-columns { display: grid; grid-template-columns: minmax(260px, 380px) 1fr; gap: 24px; }
@media (max-width: 900px) { .model-columns { grid-template-columns: 1fr; } }
.section-label { display: flex; align-items: center; gap: 10px; margin-bottom: 12px; font-size: 13px; }
.section-label span { color: #7a8f99; font-size: 12px; }
.add-block { margin-left: auto; background: none; border: 1px dashed #9fc4cd; color: #247d91; border-radius: 6px; padding: 4px 12px; font-size: 12px; }
.row-item { display: flex; gap: 8px; margin-bottom: 8px; align-items: center; }
.row-item input { padding: 7px 10px; border: 1px solid #c8d5da; border-radius: 6px; font-size: 13px; font-family: inherit; background: #fbfdfe; color: inherit; }
.row-item .level { width: 70px; }
.row-item .zone-key { width: 130px; font-family: 'Cascadia Code', Consolas, monospace; font-size: 12px; }
.row-item .grow { flex: 1; }
.row-del { background: none; border: none; color: #b14040; font-size: 16px; padding: 2px 6px; border-radius: 4px; }
.row-del:hover { background: #fdecec; }
.zone-item { border: 1px solid #e5ecef; border-radius: 8px; padding: 10px 12px; margin-bottom: 10px; }
.zone-floors { margin: 4px 0 8px; }
.zone-desc { width: 100%; box-sizing: border-box; padding: 7px 10px; border: 1px solid #c8d5da; border-radius: 6px; font-size: 12px; font-family: inherit; background: #fbfdfe; color: inherit; }
.upload-bar { display: flex; gap: 14px; align-items: center; flex-wrap: wrap; }
.file-pick { flex: 1; min-width: 260px; display: flex; flex-direction: column; gap: 4px; padding: 16px 18px; border: 1px dashed #9fc4cd; border-radius: 8px; cursor: pointer; font-size: 13px; color: #405862; background: #fbfdfe; }
.file-pick.drag { border-color: #247d91; background: #e3f2f5; }
.file-pick span { font-size: 12px; color: #a5b6bd; }
.toast { position: fixed; left: 50%; bottom: 28px; transform: translateX(-50%) translateY(20px); background: #29414d; color: #fff; padding: 10px 20px; border-radius: 8px; font-size: 13px; opacity: 0; pointer-events: none; transition: all .25s ease; z-index: 60; }
.toast.show { opacity: 1; transform: translateX(-50%) translateY(0); }
</style>
