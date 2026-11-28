<template>
  <div class="modeling-page">
    <main>
      <div class="title-row">
        <div>
          <div class="eyebrow">CAD Modeling Workbench</div>
          <h1>CAD 建模</h1>
          <p class="subtitle">
            上传 DXF → 预检与质量清单 → 导入草稿 → 编辑对象 → 核对绑定 → 发布 / 回退。
            写入仅在 Workbench 模式开放，客户角色只能读取已发布版本。
          </p>
        </div>
        <div class="badge-row">
          <span class="badge" :class="project.capabilities?.mode === 'Workbench' ? 'ok' : 'warn'">
            {{ project.capabilities?.mode || 'Runtime' }}
          </span>
          <span v-if="!can('model:edit')" class="badge warn">只读（缺 model:edit）</span>
        </div>
      </div>

      <div class="tabs">
        <button v-for="tab in tabs" :key="tab.key" type="button" :class="{ on: activeTab === tab.key }"
          @click="activeTab = tab.key">{{ tab.label }}</button>
      </div>

      <p v-if="error" class="alert error">{{ error }}</p>
      <p v-if="notice" class="alert ok">{{ notice }}</p>

      <!-- ================= 导入 ================= -->
      <section v-show="activeTab === 'import'" class="layout">
        <div class="card">
          <div class="card-head">
            <h2>1. 选择图纸</h2>
            <span class="hint">支持 ASCII DXF（R2000–R2018）；二进制 DXF 会被预检拒绝。</span>
          </div>
          <div class="card-body">
            <div class="upload-row">
              <input id="dxfFile" ref="fileInput" type="file" accept=".dxf" @change="onFileChange">
              <label class="field inline">
                <span>场景 ID</span>
                <input v-model.trim="sceneId" maxlength="64" placeholder="default">
              </label>
              <label class="field inline">
                <span>楼层</span>
                <select v-model.number="floorLevel">
                  <option v-for="floor in floors" :key="floor.level" :value="floor.level">
                    {{ floor.name }}（{{ floor.level }}F, 标高 {{ floor.elevation || 0 }}m）
                  </option>
                  <option v-if="!floors.length" :value="1">一层（1F）</option>
                </select>
              </label>
              <button class="primary" type="button" :disabled="busy || !file" @click="startImport">
                {{ busy ? '处理中…' : '上传并解析' }}
              </button>
            </div>
            <p class="hint">楼层标高来自项目管理 → 建模配置；改层请先去项目管理页维护。</p>
          </div>
        </div>

        <div v-if="job" class="card">
          <div class="card-head">
            <h2>2. 解析进度</h2>
            <span class="badge" :class="statusClass(job.status)">{{ job.status }}</span>
          </div>
          <div class="card-body">
            <div class="progress"><i :style="{ width: (job.progress || 0) + '%' }"></i></div>
            <p class="hint">阶段：{{ job.stage || '-' }} · 尝试 {{ job.attempt || 0 }} 次<span
              v-if="job.cancelRequested"> · 已请求取消</span></p>
            <div class="actions">
              <button type="button" class="ghost" :disabled="busy" @click="refreshJob">刷新</button>
              <button v-if="job.status === 'queued' || job.status === 'running'" type="button" class="ghost"
                @click="cancelJob">取消作业</button>
              <button type="button" class="primary" :disabled="busy || job.status !== 'succeeded'"
                @click="importDraft">导入为草稿</button>
            </div>
            <p v-if="job.status === 'waiting_input'" class="alert warn">
              质量清单存在阻断项，作业停在待补录。请在下方问题列表修正图纸后重新上传。
            </p>
            <pre v-if="job.error" class="report">{{ pretty(job.error) }}</pre>
          </div>
        </div>

        <div v-if="report" class="card">
          <div class="card-head">
            <h2>3. 预检与质量</h2>
            <div class="badge-row">
              <span class="badge" :class="statusClass(report.precheck?.status)">预检 {{ report.precheck?.status }}</span>
              <span class="badge" :class="statusClass(report.quality?.status)">质量 {{ report.quality?.status }}</span>
            </div>
          </div>
          <div class="card-body">
            <div class="metric-row">
              <div class="metric"><b>{{ report.entities?.entities ?? '-' }}</b><span>实体</span></div>
              <div class="metric"><b>{{ report.coverage?.nestedInserts ?? 0 }}</b><span>嵌套块</span></div>
              <div class="metric"><b>{{ report.cleanup?.removed?.duplicates ?? 0 }}</b><span>重复几何</span></div>
              <div class="metric"><b>{{ report.cleanup?.removed?.frames ?? 0 }}</b><span>图框</span></div>
              <div class="metric"><b>{{ report.quality?.summary?.objects ?? 0 }}</b><span>设备对象</span></div>
            </div>

            <h3>待确认 / 阻断项</h3>
            <p v-if="!qualityItems.length" class="hint">没有待确认项。</p>
            <ul v-else class="issue-list">
              <li v-for="(item, index) in qualityItems" :key="index" :class="item.severity">
                <span class="code">{{ item.code }}</span>
                <span class="msg">{{ item.message }}</span>
                <small v-if="item.objectId">{{ item.objectId }}</small>
              </li>
            </ul>

            <h3>预检问题</h3>
            <p v-if="!precheckItems.length" class="hint">预检无问题。</p>
            <ul v-else class="issue-list">
              <li v-for="(item, index) in precheckItems" :key="index" :class="item.severity">
                <span class="code">{{ item.code }}</span>
                <span class="msg">{{ item.message }}</span>
                <small v-if="item.suggestion">{{ item.suggestion }}</small>
              </li>
            </ul>

            <details class="raw">
              <summary>原始报告（覆盖率 / 清洗 / 分类）</summary>
              <pre class="report">{{ pretty({ coverage: report.coverage, cleanup: report.cleanup, classification: report.classification, entities: report.entities }) }}</pre>
            </details>
          </div>
        </div>
      </section>

      <!-- ================= 版本与对象 ================= -->
      <section v-show="activeTab === 'versions'" class="layout two-col">
        <div class="card">
          <div class="card-head">
            <h2>版本</h2>
            <button type="button" class="ghost" @click="loadVersions">刷新</button>
          </div>
          <div class="card-body">
            <p v-if="!versions.length" class="hint">尚无场景版本；请先在「导入」页生成草稿。</p>
            <ul v-else class="version-list">
              <li v-for="version in versions" :key="version.version" :class="{ on: version.version === selectedVersion }"
                @click="selectVersion(version)">
                <div class="version-line">
                  <b>{{ version.version }}</b>
                  <span class="badge" :class="statusClass(version.status === 'published' ? 'succeeded' : 'draft')">
                    {{ version.status }}
                  </span>
                </div>
                <small>{{ version.objectCount }} 对象 · {{ formatTime(version.createdAt) }} · {{ version.createdBy }}</small>
              </li>
            </ul>
          </div>
        </div>

        <div class="card">
          <div class="card-head">
            <h2>对象（{{ objects.length }}）</h2>
            <span v-if="selectedVersion" class="hint">基线 {{ selectedVersion }}</span>
          </div>
          <div class="card-body">
            <p v-if="!objects.length" class="hint">选择左侧版本查看对象。</p>
            <div v-else class="table-wrap">
              <table>
                <thead>
                  <tr><th>对象</th><th>类型</th><th>规则</th><th>尺寸 (m)</th><th>朝向</th><th>修改</th></tr>
                </thead>
                <tbody>
                  <tr v-for="item in objects" :key="item.id">
                    <td class="mono">{{ item.id }}</td>
                    <td>{{ item.kind }}</td>
                    <td>{{ item.params?.rule || '-' }}</td>
                    <td class="mono">{{ item.size?.width }} × {{ item.size?.length }} × {{ item.size?.height }}</td>
                    <td class="mono">{{ item.yawDeg }}°</td>
                    <td>
                      <button v-if="can('model:edit')" type="button" class="link" @click="openEdit(item)">编辑</button>
                      <span v-else class="hint">-</span>
                    </td>
                  </tr>
                </tbody>
              </table>
            </div>
            <div class="actions">
              <button type="button" class="ghost" :disabled="!selectedVersion" @click="openPreview">三维预览</button>
              <label class="check"><input type="checkbox" v-model="allowUnbound"> 允许未绑定静态对象</label>
              <button type="button" class="primary" :disabled="busy || !selectedVersion || !can('model:publish')"
                @click="publish(selectedVersion)">发布选中版本</button>
            </div>
            <p v-if="summary" class="hint">
              绑定：{{ summary.bound }}/{{ summary.objects }} 已绑定 · 冲突 {{ summary.conflicts }} · 跨层未绑定 {{ summary.crossFloorUnbound?.length || 0 }}
            </p>
          </div>
        </div>

        <div v-if="editing" class="card modal">
          <div class="card-head">
            <h2>编辑对象</h2>
            <button type="button" class="ghost" @click="editing = null">关闭</button>
          </div>
          <div class="card-body">
            <p class="mono">{{ editing.id }}</p>
            <div class="form-grid">
              <label class="field"><span>朝向 yawDeg</span>
                <input v-model.number="editForm.yawDeg" type="number" step="0.1"></label>
              <label class="field"><span>高度 height (m)</span>
                <input v-model.number="editForm.height" type="number" step="0.05" min="0.05"></label>
            </div>
            <p class="hint">
              假定值：{{ (editing.assumed || []).join('、') || '无' }}；
              来源：图纸编号 {{ editing.source?.drawingNo }} / 句柄 {{ editing.source?.handle || '-' }}
            </p>
            <div class="actions">
              <button type="button" class="ghost" @click="editing = null">取消</button>
              <button type="button" class="primary" :disabled="busy || !can('model:edit')" @click="submitChange">提交变更</button>
            </div>
            <p class="hint">变更集只能修改参数与几何，不能改对象 ID/类型/楼层；提交后生成新草稿版本。</p>
          </div>
        </div>
      </section>

      <!-- ================= 绑定 ================= -->
      <section v-show="activeTab === 'bindings'" class="layout">
        <div class="card">
          <div class="card-head">
            <h2>绑定审查</h2>
            <button type="button" class="ghost" @click="loadBindings">刷新</button>
          </div>
          <div class="card-body">
            <div v-if="summary" class="metric-row">
              <div class="metric"><b>{{ summary.objects }}</b><span>场景对象</span></div>
              <div class="metric"><b>{{ summary.bound }}</b><span>已绑定</span></div>
              <div class="metric"><b>{{ summary.unbound }}</b><span>未绑定</span></div>
              <div class="metric"><b>{{ summary.conflicts }}</b><span>冲突</span></div>
              <div class="metric"><b>{{ summary.crossFloorUnbound?.length || 0 }}</b><span>跨层未绑定</span></div>
            </div>
            <p v-if="summary && !summary.readyToPublish" class="alert warn">
              发布被阻断：存在冲突或跨层设备未绑定（跨层设备必须各自对应一个网关设备）。
            </p>

            <div class="table-wrap">
              <table>
                <thead>
                  <tr><th>对象</th><th>业务编号</th><th>网关 ID</th><th>协议</th><th>状态</th><th></th></tr>
                </thead>
                <tbody>
                  <tr v-for="row in bindingRows" :key="row.id">
                    <td class="mono">{{ row.id }}<small v-if="row.crossFloor"> · 跨层</small></td>
                    <td><input v-model.trim="row.businessCode" maxlength="40" :disabled="!can('model:edit')"></td>
                    <td><input v-model.trim="row.gatewayId" maxlength="64" :disabled="!can('model:edit')"></td>
                    <td>
                      <select v-model="row.protocol" :disabled="!can('model:edit')">
                        <option value="none">none</option><option value="s7">s7</option><option value="modbus">modbus</option>
                      </select>
                    </td>
                    <td>
                      <select v-model="row.status" :disabled="!can('model:edit')">
                        <option value="draft">draft</option><option value="confirmed">confirmed</option>
                        <option value="conflict">conflict</option><option value="unbound">unbound</option>
                      </select>
                    </td>
                    <td class="actions-cell">
                      <button type="button" class="link" :disabled="busy || !can('model:edit')" @click="saveBinding(row)">保存</button>
                      <button v-if="row.bound" type="button" class="link danger" :disabled="busy || !can('model:edit')"
                        @click="deleteBinding(row)">解绑</button>
                    </td>
                  </tr>
                </tbody>
              </table>
            </div>
            <p class="hint">业务编号在同一场景内唯一；跨层设备（floor=*）只允许一个运行实例，必须绑定到唯一网关设备。</p>
          </div>
        </div>
      </section>

      <!-- ================= 照片标定 ================= -->
      <section v-show="activeTab === 'photo'" class="layout">
        <div class="card">
          <div class="card-head">
            <h2>照片标定（P4）</h2>
            <span class="badge" :class="photoCalibration ? statusClass(photoCalibration.status === 'pass' ? 'pass' : 'fail') : ''">
              {{ photoCalibration ? photoCalibration.status + ' / ' + photoCalibration.evidenceLevel : '未求解' }}
            </span>
          </div>
          <div class="card-body">
            <p class="hint">
              求解点用于拟合，验证点必须独立——只有验证点的重投影误差 ≤ 中位 2px / P95 4px 才算达标。
              没有验证点时状态是 unverified，不能当作通过。当前为无畸变假设。
            </p>
            <div class="upload-row">
              <input ref="photoInput" type="file" accept="image/jpeg,image/png" @change="onPhotoChange">
              <label class="field inline"><span>场景版本</span>
                <select v-model="photoVersion">
                  <option v-for="version in versions" :key="version.version" :value="version.version">{{ version.version }}</option>
                </select>
              </label>
              <button class="ghost" type="button" :disabled="photoBusy || !photoFile" @click="uploadPhoto">上传照片</button>
              <button class="primary" type="button" :disabled="photoBusy || !photoAsset || !photoVersion" @click="startCalibration">
                {{ photoBusy ? '求解中…' : '求解标定' }}
              </button>
            </div>
            <label class="field">
              <span>控制点（JSON：solvePoints / validatePoints，pixel=[u,v] world=[x,y,z]）</span>
              <textarea v-model="photoPoints" rows="8" class="mono" spellcheck="false"></textarea>
            </label>
            <div class="actions">
              <button type="button" class="primary" :disabled="photoBusy || !photoJob || photoJob.status !== 'succeeded'"
                @click="saveCalibration">保存标定</button>
              <span class="hint" v-if="photoJob">作业 {{ photoJob.status }} · {{ photoJob.stage }}</span>
            </div>
            <p v-if="photoError" class="alert warn">{{ photoError }}</p>
            <div v-if="photoCalibration" class="metric-row">
              <div class="metric"><b>{{ photoCalibration.validate?.medianPx ?? '-' }}</b><span>验证中位 px</span></div>
              <div class="metric"><b>{{ photoCalibration.validate?.p95Px ?? '-' }}</b><span>验证 P95 px</span></div>
              <div class="metric"><b>{{ photoCalibration.validate?.worldMedianMm ?? '-' }}</b><span>世界误差 mm</span></div>
              <div class="metric"><b>{{ photoCalibration.validate?.count ?? 0 }}</b><span>验证点</span></div>
              <div class="metric"><b>{{ photoCalibration.camera?.intrinsics?.fx?.toFixed?.(1) ?? '-' }}</b><span>fx</span></div>
            </div>
            <h3>历史标定</h3>
            <p v-if="!calibrations.length" class="hint">该场景还没有保存过的标定。</p>
            <ul v-else class="issue-list">
              <li v-for="item in calibrations" :key="item.id">
                <span class="code">{{ item.sceneVersion }}</span>
                <span class="msg">{{ item.status }} / {{ item.evidenceLevel }}</span>
                <small>{{ item.medianPx ?? '-' }}px · {{ item.worldMedianMm ?? '-' }}mm · {{ formatTime(item.createdAt) }}</small>
              </li>
            </ul>
          </div>
        </div>
      </section>

      <!-- ================= AI 提案 ================= -->
      <section v-show="activeTab === 'ai'" class="layout">
        <div class="card">
          <div class="card-head">
            <h2>AI 提案（P5）</h2>
            <span class="badge" :class="aiProvider === 'heuristic' ? 'warn' : 'ok'">{{ aiProvider || '未生成' }}</span>
          </div>
          <div class="card-body">
            <p class="hint">
              AI 只产出变更集草稿，必须人工批准才生成版本；字段白名单、范围校验与人工变更完全一致。
              未配置模型密钥时使用离线启发式（只做明显的轴对齐吸附）。
            </p>
            <div class="upload-row">
              <label class="field inline"><span>基线版本</span>
                <select v-model="aiBaseVersion">
                  <option v-for="version in versions" :key="version.version" :value="version.version">{{ version.version }}</option>
                </select>
              </label>
              <label class="field inline"><span>补充说明（可选）</span>
                <input v-model.trim="aiHint" maxlength="200" placeholder="例如：只检查朝向">
              </label>
              <button class="primary" type="button" :disabled="aiBusy || !aiBaseVersion" @click="generateProposal">
                {{ aiBusy ? '生成中…' : '生成提案' }}
              </button>
            </div>
            <p v-if="aiError" class="alert warn">{{ aiError }}</p>
            <h3>待审批 / 历史</h3>
            <p v-if="!proposals.length" class="hint">还没有提案。</p>
            <ul v-else class="version-list">
              <li v-for="proposal in proposals" :key="proposal.id">
                <div class="version-line">
                  <b>{{ proposal.id.slice(0, 8) }}</b>
                  <span class="badge" :class="statusClass(proposal.status === 'approved' ? 'succeeded' : proposal.status === 'rejected' ? 'fail' : 'draft')">
                    {{ proposal.status }}
                  </span>
                </div>
                <small>{{ proposal.provider }}@{{ proposal.model }} · 基线 {{ proposal.baseVersion }} ·
                  {{ (proposal.changes || []).length }} 条变更</small>
                <p class="hint">{{ proposal.rationale }}</p>
                <div class="actions" v-if="proposal.status === 'pending'">
                  <button type="button" class="primary" :disabled="aiBusy" @click="decideProposal(proposal, true)">批准并生成版本</button>
                  <button type="button" class="ghost" :disabled="aiBusy" @click="decideProposal(proposal, false)">拒绝</button>
                </div>
                <p v-else-if="proposal.resultVersion" class="hint">结果版本：{{ proposal.resultVersion }}</p>
              </li>
            </ul>
          </div>
        </div>
      </section>
    </main>
  </div>
</template>

<script setup>
import { computed, onMounted, onBeforeUnmount, ref } from 'vue';
import { useRouter } from 'vue-router';
import { apiRequest } from '../api';
import { can } from '../store/auth';
import { project, projectPath } from '../store/project';

const router = useRouter();
const tabs = [
  { key: 'import', label: '导入' },
  { key: 'versions', label: '版本与对象' },
  { key: 'bindings', label: '绑定' },
  { key: 'photo', label: '照片标定' },
  { key: 'ai', label: 'AI 提案' }
];
const activeTab = ref('import');
const sceneId = ref('default');
const floorLevel = ref(1);
const file = ref(null);
const fileInput = ref(null);
const busy = ref(false);
const error = ref('');
const notice = ref('');
const job = ref(null);
const report = ref(null);
const versions = ref([]);
const selectedVersion = ref('');
const sceneDocument = ref(null);
const summary = ref(null);
const bindings = ref([]);
const editing = ref(null);
const editForm = ref({ yawDeg: 0, height: 1 });
const allowUnbound = ref(false);
let pollTimer = null;

const base = computed(() => `/api/projects/${encodeURIComponent(project.code)}/modeling`);
const floors = computed(() => project.capabilities?.model?.floors || []);
const objects = computed(() => sceneDocument.value?.objects || []);
const qualityItems = computed(() => report.value?.quality?.items || []);
const precheckItems = computed(() => report.value?.precheck?.issues || []);

const bindingRows = computed(() => {
  const byObject = new Map(bindings.value.map(item => [item.objectId, item]));
  return objects.value.map(item => {
    const current = byObject.get(item.id) || {};
    return {
      id: item.id,
      crossFloor: item.floor === '*',
      bound: Boolean(byObject.get(item.id)),
      businessCode: current.businessCode || item.source?.drawingNo || '',
      drawingNo: item.source?.drawingNo || '',
      gatewayId: current.gatewayId || '',
      protocol: current.protocol || 'none',
      status: current.status || 'draft'
    };
  });
});

function pretty(value) {
  try { return JSON.stringify(value, null, 2); } catch { return String(value); }
}
function formatTime(value) {
  if (!value) return '-';
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? String(value) : date.toLocaleString('zh-CN', { hour12: false });
}
function statusClass(status) {
  if (['succeeded', 'pass', 'published', 'confirmed'].includes(status)) return 'ok';
  if (['failed', 'fail', 'blocking', 'conflict'].includes(status)) return 'bad';
  if (['warning', 'waiting_input', 'draft', 'running'].includes(status)) return 'warn';
  return '';
}
function clearMessages() { error.value = ''; notice.value = ''; }

function onFileChange(event) {
  const selected = event.target.files && event.target.files[0];
  file.value = selected || null;
}

async function upload() {
  const form = new FormData();
  form.append('kind', 'dxf');
  form.append('file', file.value);
  const response = await fetch(`${base.value}/assets`, {
    method: 'POST', credentials: 'same-origin', body: form
  });
  if (!response.ok) {
    let detail = `上传失败 (${response.status})`;
    try { detail = (await response.json()).detail || detail; } catch { /* 非 JSON 响应 */ }
    throw new Error(detail);
  }
  return response.json();
}

async function startImport() {
  clearMessages();
  if (!file.value) { error.value = '请选择 DXF 文件。'; return; }
  if (!can('model:edit')) { error.value = '当前账号没有 model:edit 权限。'; return; }
  busy.value = true;
  job.value = null;
  report.value = null;
  try {
    const asset = await upload();
    const payload = {
      assetId: asset.id,
      kind: 'dxf.parse',
      input: {
        sceneId: sceneId.value || 'default',
        floors: floorLevel.value === 1 && !floors.value.length
          ? [{ level: 1, name: '一层', elevation: 0 }]
          : floors.value.filter(floor => floor.level === floorLevel.value)
      }
    };
    job.value = await apiRequest(`${base.value}/jobs`, { method: 'POST', body: JSON.stringify(payload) });
    startPolling();
  } catch (exception) {
    error.value = exception.message;
  } finally {
    busy.value = false;
  }
}

function startPolling() {
  stopPolling();
  pollTimer = setInterval(refreshJob, 900);
}
function stopPolling() {
  if (pollTimer) { clearInterval(pollTimer); pollTimer = null; }
}
onBeforeUnmount(stopPolling);

async function refreshJob() {
  if (!job.value) return;
  try {
    const current = await apiRequest(`${base.value}/jobs/${job.value.id}`);
    job.value = current;
    if (['succeeded', 'failed', 'waiting_input', 'cancelled'].includes(current.status)) {
      stopPolling();
      await loadJobReport(current);
    }
  } catch (exception) {
    stopPolling();
    error.value = exception.message;
  }
}

// 作业产出里带着预检/覆盖/清洗/质量四份报告，导入页要原样展示，不能只显示"成功"。
async function loadJobReport(current) {
  if (!current.hasOutput) return;
  try {
    const document = await apiRequest(`${base.value}/jobs/${current.id}/scene`);
    report.value = {
      precheck: document.precheck || null,
      coverage: document.coverage || null,
      cleanup: document.cleanup || null,
      quality: document.quality || null,
      classification: document.classification || null,
      entities: { entities: document.objects?.length ?? 0 }
    };
  } catch (exception) {
    error.value = `读取作业报告失败：${exception.message}`;
  }
}

async function cancelJob() {
  if (!job.value) return;
  try {
    job.value = await apiRequest(`${base.value}/jobs/${job.value.id}/cancel`, { method: 'POST' });
  } catch (exception) { error.value = exception.message; }
}

async function importDraft() {
  clearMessages();
  busy.value = true;
  try {
    const result = await apiRequest(`${base.value}/import`, {
      method: 'POST',
      body: JSON.stringify({ jobId: job.value.id, sceneId: sceneId.value || 'default' })
    });
    notice.value = `已导入草稿 ${result.info.version}（${result.info.objectCount} 个对象）。`;
    await loadVersions();
    selectedVersion.value = result.info.version;
    await selectVersion(result.info);
    activeTab.value = 'versions';
  } catch (exception) {
    error.value = exception.message;
  } finally {
    busy.value = false;
  }
}

async function loadVersions() {
  try {
    versions.value = await apiRequest(`${base.value}/scenes?sceneId=${encodeURIComponent(sceneId.value || 'default')}`);
  } catch (exception) {
    versions.value = [];
    if (exception.status !== 404) error.value = exception.message;
  }
}

async function selectVersion(version) {
  selectedVersion.value = version.version;
  try {
    const detail = await apiRequest(
      `${base.value}/scenes/${encodeURIComponent(version.version)}?sceneId=${encodeURIComponent(sceneId.value || 'default')}`);
    sceneDocument.value = detail.sceneDocument;
    await loadBindings();
  } catch (exception) {
    sceneDocument.value = null;
    error.value = exception.message;
  }
}

function openEdit(item) {
  editing.value = item;
  editForm.value = { yawDeg: item.yawDeg ?? 0, height: item.size?.height ?? 1 };
}

async function submitChange() {
  clearMessages();
  if (!editing.value || !selectedVersion.value) return;
  busy.value = true;
  try {
    const body = {
      schemaVersion: 1,
      projectCode: project.code,
      changeSetId: `ui-${Date.now()}`,
      baseVersion: selectedVersion.value,
      idempotencyKey: `ui-${project.code}-${Date.now()}-${Math.random().toString(36).slice(2, 8)}`,
      author: 'ui',
      origin: 'manual',
      changes: [
        { objectId: editing.value.id, field: 'yawDeg', after: Number(editForm.value.yawDeg), unit: 'deg' },
        { objectId: editing.value.id, field: 'size.height', after: Number(editForm.value.height), unit: 'm' }
      ]
    };
    const result = await apiRequest(
      `${base.value}/scenes/${encodeURIComponent(selectedVersion.value)}/changes?sceneId=${encodeURIComponent(sceneId.value || 'default')}`,
      { method: 'POST', body: JSON.stringify(body) });
    notice.value = `变更已应用，生成 ${result.info.version}（${result.applied} 条）。`;
    editing.value = null;
    await loadVersions();
    await selectVersion(result.info);
  } catch (exception) {
    error.value = exception.message;
  } finally {
    busy.value = false;
  }
}

function openPreview() {
  if (!selectedVersion.value) return;
  router.push({ path: projectPath(project.code), hash: `#preview=${selectedVersion.value}` });
}

async function publish(version) {
  clearMessages();
  busy.value = true;
  try {
    const query = new URLSearchParams({
      sceneId: sceneId.value || 'default',
      allowUnbound: String(allowUnbound.value)
    });
    await apiRequest(`${base.value}/scenes/${encodeURIComponent(version)}/publish?${query}`, { method: 'POST' });
    notice.value = `已发布 ${version}；Runtime 现在读取该版本。`;
    await loadVersions();
  } catch (exception) {
    error.value = exception.message;
  } finally {
    busy.value = false;
  }
}

async function loadBindings() {
  try {
    bindings.value = await apiRequest(
      `${base.value}/bindings?sceneId=${encodeURIComponent(sceneId.value || 'default')}`);
    summary.value = (await apiRequest(
      `${base.value}/bindings/summary?sceneId=${encodeURIComponent(sceneId.value || 'default')}${
        selectedVersion.value ? `&version=${encodeURIComponent(selectedVersion.value)}` : ''}`)).summary;
  } catch (exception) {
    if (exception.status !== 404) error.value = exception.message;
  }
}

async function saveBinding(row) {
  clearMessages();
  busy.value = true;
  try {
    const result = await apiRequest(
      `${base.value}/bindings/${encodeURIComponent(row.id)}?sceneId=${encodeURIComponent(sceneId.value || 'default')}`,
      {
        method: 'PUT',
        body: JSON.stringify({
          businessCode: row.businessCode, gatewayId: row.gatewayId, protocol: row.protocol,
          status: row.status, sourceDrawingNo: row.drawingNo
        })
      });
    summary.value = result.summary;
    await loadBindings();
    notice.value = `已保存 ${row.id} 的绑定。`;
  } catch (exception) {
    error.value = exception.message;
  } finally {
    busy.value = false;
  }
}

async function deleteBinding(row) {
  clearMessages();
  busy.value = true;
  try {
    await apiRequest(
      `${base.value}/bindings/${encodeURIComponent(row.id)}?sceneId=${encodeURIComponent(sceneId.value || 'default')}`,
      { method: 'DELETE' });
    await loadBindings();
    notice.value = `已解绑 ${row.id}。`;
  } catch (exception) {
    error.value = exception.message;
  } finally {
    busy.value = false;
  }
}


// ---------------- 照片标定 ----------------
const photoInput = ref(null);
const photoFile = ref(null);
const photoAsset = ref(null);
const photoVersion = ref('');
const photoPoints = ref(JSON.stringify({
  solvePoints: [{ pixel: [0, 0], world: [0, 0, 0] }],
  validatePoints: [{ pixel: [0, 0], world: [0, 0, 0] }]
}, null, 2));
const photoJob = ref(null);
const photoCalibration = ref(null);
const photoError = ref('');
const photoBusy = ref(false);
const calibrations = ref([]);

function onPhotoChange(event) {
  const selected = event.target.files && event.target.files[0];
  photoFile.value = selected || null;
}

async function uploadPhoto() {
  photoBusy.value = true; photoError.value = '';
  try {
    const form = new FormData();
    form.append('kind', 'photo');
    form.append('file', photoFile.value);
    const response = await fetch(`${base.value}/assets`, { method: 'POST', credentials: 'same-origin', body: form });
    if (!response.ok) throw new Error(`照片上传失败 (${response.status})`);
    photoAsset.value = await response.json();
    notice.value = `照片已上传：${photoAsset.value.displayName}`;
  } catch (exception) { photoError.value = exception.message; }
  finally { photoBusy.value = false; }
}

async function startCalibration() {
  photoBusy.value = true; photoError.value = ''; photoCalibration.value = null;
  try {
    let points;
    try { points = JSON.parse(photoPoints.value); }
    catch { throw new Error('控制点不是合法 JSON'); }
    const payload = {
      assetId: photoAsset.value.id,
      kind: 'photo.calibrate',
      input: {
        photoAssetId: photoAsset.value.id,
        sceneId: sceneId.value || 'default',
        sceneVersion: photoVersion.value,
        image: { width: 0, height: 0 },
        solvePoints: points.solvePoints || [],
        validatePoints: points.validatePoints || []
      }
    };
    photoJob.value = await apiRequest(`${base.value}/jobs`, { method: 'POST', body: JSON.stringify(payload) });
    for (let attempt = 0; attempt < 40; attempt += 1) {
      await new Promise(resolve => setTimeout(resolve, 700));
      photoJob.value = await apiRequest(`${base.value}/jobs/${photoJob.value.id}`);
      if (['succeeded', 'failed', 'waiting_input', 'cancelled'].includes(photoJob.value.status)) break;
    }
    if (photoJob.value.status !== 'succeeded') throw new Error(`标定作业 ${photoJob.value.status}`);
    const output = await apiRequest(`${base.value}/jobs/${photoJob.value.id}/output`);
    photoCalibration.value = output.calibration || null;
  } catch (exception) { photoError.value = exception.message; }
  finally { photoBusy.value = false; }
}

async function saveCalibration() {
  photoBusy.value = true; photoError.value = '';
  try {
    const record = await apiRequest(`${base.value}/photo-calibrations`, {
      method: 'POST',
      body: JSON.stringify({
        jobId: photoJob.value.id, sceneId: sceneId.value || 'default', sceneVersion: photoVersion.value
      })
    });
    notice.value = `标定已保存：${record.status}/${record.evidenceLevel}`;
    await loadCalibrations();
  } catch (exception) { photoError.value = exception.message; }
  finally { photoBusy.value = false; }
}

async function loadCalibrations() {
  try {
    calibrations.value = await apiRequest(
      `${base.value}/photo-calibrations?sceneId=${encodeURIComponent(sceneId.value || 'default')}`);
  } catch { calibrations.value = []; }
}

// ---------------- AI 提案 ----------------
const aiBaseVersion = ref('');
const aiHint = ref('');
const aiBusy = ref(false);
const aiError = ref('');
const aiProvider = ref('');
const proposals = ref([]);

async function generateProposal() {
  aiBusy.value = true; aiError.value = '';
  try {
    const result = await apiRequest(`${base.value}/ai/proposals`, {
      method: 'POST',
      body: JSON.stringify({ sceneId: sceneId.value || 'default', baseVersion: aiBaseVersion.value, hint: aiHint.value })
    });
    aiProvider.value = result.proposal.provider;
    notice.value = `已生成提案（${result.applied} 条变更），等待审批。`;
    await loadProposals();
  } catch (exception) { aiError.value = exception.message; }
  finally { aiBusy.value = false; }
}

async function decideProposal(proposal, approve) {
  aiBusy.value = true; aiError.value = '';
  try {
    if (approve) {
      const result = await apiRequest(
        `${base.value}/ai/proposals/${encodeURIComponent(proposal.id)}/approve?sceneId=${encodeURIComponent(sceneId.value || 'default')}`,
        { method: 'POST' });
      notice.value = `提案已批准，生成 ${result.info.version}。`;
      await loadVersions();
      await selectVersion(result.info);
    } else {
      await apiRequest(`${base.value}/ai/proposals/${encodeURIComponent(proposal.id)}/reject`, { method: 'POST' });
      notice.value = '提案已拒绝。';
    }
    await loadProposals();
  } catch (exception) { aiError.value = exception.message; }
  finally { aiBusy.value = false; }
}

async function loadProposals() {
  try {
    proposals.value = await apiRequest(
      `${base.value}/ai/proposals?sceneId=${encodeURIComponent(sceneId.value || 'default')}`);
  } catch { proposals.value = []; }
}

onMounted(async () => {
  await loadVersions();
  const published = versions.value.find(item => item.status === 'published');
  const latest = published || versions.value[0];
  if (latest) await selectVersion(latest);
  else await loadBindings();
  photoVersion.value = latest ? latest.version : '';
  aiBaseVersion.value = latest ? latest.version : '';
  await Promise.all([loadCalibrations(), loadProposals()]);
});
</script>

<style scoped>
.modeling-page { min-height: 100%; background: #f3f6f8; color: #29414d; }
.modeling-page main { max-width: 1280px; margin: 0 auto; padding: 28px 24px 64px; }
.title-row { display: flex; justify-content: space-between; gap: 16px; align-items: flex-start; }
.eyebrow { font-size: 11px; letter-spacing: .18em; text-transform: uppercase; color: #7b8f99; }
h1 { margin: 6px 0 6px; font-size: 26px; }
.subtitle { margin: 0; max-width: 760px; color: #5b7280; font-size: 13px; line-height: 1.7; }
.badge-row { display: flex; gap: 8px; flex-wrap: wrap; }
.badge { border-radius: 999px; padding: 2px 10px; font-size: 12px; border: 1px solid #d8e1e5; background: #fff; }
.badge.ok { color: #15803d; border-color: #bbe3c8; background: #f0fbf4; }
.badge.warn { color: #b45309; border-color: #f0d9a8; background: #fffaf0; }
.badge.bad { color: #b91c1c; border-color: #f3c1c1; background: #fff5f5; }
.tabs { display: flex; gap: 8px; margin: 20px 0 16px; }
.tabs button { border: 1px solid #d8e1e5; background: #fff; border-radius: 8px; padding: 8px 18px; cursor: pointer; font-size: 13px; }
.tabs button.on { border-color: #247d91; color: #247d91; box-shadow: 0 0 0 2px rgba(36,125,145,.12); }
.alert { border-radius: 8px; padding: 10px 14px; font-size: 13px; margin: 0 0 14px; }
.alert.error { background: #fff5f5; border: 1px solid #f3c1c1; color: #b91c1c; }
.alert.ok { background: #f0fbf4; border: 1px solid #bbe3c8; color: #15803d; }
.alert.warn { background: #fffaf0; border: 1px solid #f0d9a8; color: #b45309; }
.layout { display: grid; gap: 16px; }
.layout.two-col { grid-template-columns: 320px 1fr; align-items: start; }
.card { background: #fff; border: 1px solid #e3eaee; border-radius: 12px; overflow: hidden; }
.card.modal { grid-column: 1 / -1; border-color: #247d91; }
.card-head { display: flex; justify-content: space-between; align-items: center; gap: 12px; padding: 14px 18px; border-bottom: 1px solid #eef2f4; }
.card-head h2 { margin: 0; font-size: 15px; }
.card-body { padding: 16px 18px; }
.upload-row { display: flex; flex-wrap: wrap; gap: 12px; align-items: flex-end; }
.field { display: flex; flex-direction: column; gap: 4px; font-size: 12px; color: #5b7280; }
.field.inline input, .field.inline select { min-width: 150px; padding: 7px 10px; border: 1px solid #d8e1e5; border-radius: 7px; font-size: 13px; }
.field input, .field select { padding: 7px 10px; border: 1px solid #d8e1e5; border-radius: 7px; font-size: 13px; }
button { font-family: inherit; }
button.primary { border: 1px solid #247d91; background: #247d91; color: #fff; border-radius: 7px; padding: 8px 16px; font-size: 13px; cursor: pointer; }
button.primary:disabled { opacity: .45; cursor: not-allowed; }
button.ghost { border: 1px solid #d8e1e5; background: #fff; border-radius: 7px; padding: 7px 14px; font-size: 13px; cursor: pointer; }
button.link { border: none; background: none; color: #247d91; cursor: pointer; padding: 0 6px; font-size: 13px; }
button.link.danger { color: #b91c1c; }
button.link:disabled { color: #9fb0b8; cursor: not-allowed; }
.actions { display: flex; gap: 10px; align-items: center; flex-wrap: wrap; margin-top: 14px; }
.check { font-size: 12px; color: #5b7280; display: flex; gap: 6px; align-items: center; }
.progress { height: 8px; border-radius: 999px; background: #eef2f4; overflow: hidden; }
.progress i { display: block; height: 100%; background: #247d91; transition: width .3s; }
.hint { font-size: 12px; color: #7b8f99; line-height: 1.7; }
.metric-row { display: flex; gap: 22px; flex-wrap: wrap; margin-bottom: 16px; }
.metric { display: flex; flex-direction: column; }
.metric b { font-size: 20px; }
.metric span { font-size: 12px; color: #7b8f99; }
h3 { font-size: 13px; margin: 16px 0 8px; }
.issue-list { list-style: none; padding: 0; margin: 0; display: grid; gap: 6px; }
.issue-list li { display: flex; gap: 10px; align-items: baseline; font-size: 12px; padding: 7px 10px; border-radius: 7px; background: #f7fafb; }
.issue-list li.error { background: #fff5f5; }
.issue-list li.warning { background: #fffaf0; }
.issue-list .code { font-family: ui-monospace, Consolas, monospace; color: #247d91; }
.issue-list .msg { flex: 1; }
.issue-list small { color: #7b8f99; }
.report { margin: 10px 0 0; padding: 12px; background: #0f1e26; color: #cfe3ea; border-radius: 8px; font-size: 11.5px; line-height: 1.6; overflow: auto; max-height: 320px; }
.raw summary { cursor: pointer; font-size: 12px; color: #5b7280; margin-top: 14px; }
.version-list { list-style: none; padding: 0; margin: 0; display: grid; gap: 8px; }
.version-list li { border: 1px solid #e3eaee; border-radius: 9px; padding: 10px 12px; cursor: pointer; }
.version-list li.on { border-color: #247d91; box-shadow: 0 0 0 2px rgba(36,125,145,.12); }
.version-line { display: flex; justify-content: space-between; align-items: center; gap: 8px; }
.version-list small { color: #7b8f99; }
.table-wrap { overflow: auto; max-height: 460px; border: 1px solid #eef2f4; border-radius: 9px; }
table { width: 100%; border-collapse: collapse; font-size: 12.5px; }
th, td { text-align: left; padding: 8px 10px; border-bottom: 1px solid #eef2f4; vertical-align: middle; }
th { background: #f7fafb; font-weight: 600; color: #5b7280; position: sticky; top: 0; }
td input, td select { width: 100%; padding: 5px 8px; border: 1px solid #d8e1e5; border-radius: 6px; font-size: 12.5px; }
.actions-cell { white-space: nowrap; }
.mono { font-family: ui-monospace, Consolas, monospace; font-size: 12px; }
.form-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(180px, 1fr)); gap: 12px; }
@media (max-width: 900px) { .layout.two-col { grid-template-columns: 1fr; } }
</style>
