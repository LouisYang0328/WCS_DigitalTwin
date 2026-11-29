<template>
  <section class="photo-workbench">
    <div class="photo-heading">
      <div>
        <h2>现场照片修正</h2>
        <p>配准照片与场景，核对同一视角，再记录需要修正的设备参数。</p>
      </div>
      <RouterLink v-if="configPath" :to="configPath">项目照片配置</RouterLink>
    </div>

    <div class="controls">
      <label>场景版本
        <select v-model="version" :disabled="busy || running">
          <option value="">选择版本</option>
          <option v-for="item in versions" :key="item.version" :value="item.version">
            {{ item.version }} · {{ item.objectCount }} 对象
          </option>
        </select>
      </label>
      <label>已上传照片
        <select v-model="assetId" :disabled="busy || running">
          <option value="">选择照片</option>
          <option v-for="item in assets" :key="item.id" :value="item.id">{{ item.displayName }}</option>
          <option v-if="assetId && !assets.some(item => item.id === assetId)" :value="assetId">{{ assetId }}</option>
        </select>
      </label>
      <form v-if="canEdit" class="upload" @submit.prevent="uploadPhoto">
        <label>上传照片
          <input ref="picker" type="file" accept="image/jpeg,image/png" :disabled="busy || running"
            @change="photoFile = $event.target.files[0] || null">
        </label>
        <button :disabled="!photoFile || busy || running">上传</button>
      </form>
    </div>

    <p v-if="error" class="feedback error" role="alert">{{ error }}</p>
    <p v-if="notice" class="feedback success" role="status">{{ notice }}</p>
    <p v-if="!versions.length" class="hint">请先在「导入」页生成场景草稿。</p>
    <p v-if="!canEdit" class="hint">当前可以查看照片与历史配准记录。上传、求解、保存和修正需要工作台编辑权限。</p>

    <div class="photo-tabs" aria-label="照片操作">
      <button type="button" :class="{ current: step === 'calibrate' }" @click="step = 'calibrate'">控制点与配准</button>
      <button type="button" :class="{ current: step === 'compare' }"
        :disabled="!calibration" @click="step = 'compare'">同视角比对</button>
      <button v-if="config.manualCorrectionEnabled && canEdit" type="button" :class="{ current: step === 'correct' }"
        :disabled="!saved?.id" @click="step = 'correct'">人工修正</button>
    </div>

    <div v-if="step === 'calibrate'" class="calibration-grid">
      <div class="image-pane">
        <div v-if="photoUrl" class="image-frame">
          <img :key="photoUrl" :src="photoUrl" alt="待配准的现场照片" draggable="false"
            @load="readImageSize" @error="imageFailed" @click="pickPixel">
          <template v-if="imageSize">
            <span v-for="(point, index) in pointRows" v-show="pointInImage(point)" :key="point.id"
              :class="['image-marker', point.kind, { selected: point.id === selectedPoint }]" :style="markerStyle(point)">
              {{ index + 1 }}
            </span>
          </template>
        </div>
        <p v-else class="empty">选择或上传一张 JPEG / PNG 照片。</p>
        <p v-if="imageSize" class="hint">原图 {{ imageSize.width }} × {{ imageSize.height }} px。点选照片可填入像素坐标。</p>
      </div>
      <div v-if="canEdit" class="anchor-pane">
        <h3>2D–3D 控制点</h3>
        <p class="hint">
          至少 {{ config.minAnchorCount }} 个求解点，配准通过还需 {{ config.minValidationCount }} 个独立验证点。
          在不同位置和高度选取清晰、可复测的特征，坐标使用场景米制 X/Y/Z。
        </p>
        <div class="actions">
          <button type="button" :disabled="busy || running || solveCount >= 100" @click="addPoint('solve')">添加求解点</button>
          <button type="button" :disabled="busy || running || validationCount >= 100" @click="addPoint('validate')">添加验证点</button>
        </div>
        <div v-if="pointRows.length" class="table-scroll">
          <table>
            <thead><tr><th>点</th><th>U</th><th>V</th><th>X (m)</th><th>Y (m)</th><th>Z (m)</th><th></th></tr></thead>
            <tbody>
              <tr v-for="(point, index) in pointRows" :key="point.id" :class="{ active: selectedPoint === point.id }">
                <th scope="row">
                  <button type="button" :class="point.kind" :aria-pressed="selectedPoint === point.id"
                    @click="selectedPoint = point.id">{{ point.kind === 'solve' ? '求解' : '验证' }} {{ index + 1 }}</button>
                </th>
                <td v-for="axis in inputAxes" :key="axis">
                  <input v-model.number="point[axis]" :aria-label="`${index + 1} 号点 ${axis.toUpperCase()}`"
                    type="number" step="any" :disabled="busy || running" @focus="selectedPoint = point.id">
                </td>
                <td><button type="button" :disabled="busy || running"
                  :aria-label="`移除 ${index + 1} 号点`" @click="removePoint(point.id)">移除</button></td>
              </tr>
            </tbody>
          </table>
        </div>
        <details class="anchor-import">
          <summary>导入控制点 JSON</summary>
          <label>粘贴 solvePoints / validatePoints
            <textarea v-model="pointJson" rows="4" spellcheck="false" :disabled="busy || running"
              placeholder='{"solvePoints":[{"pixel":[100,200],"world":[1,2,3]}],"validatePoints":[]}'></textarea>
          </label>
          <button type="button" :disabled="!pointJson.trim() || busy || running" @click="importPoints">替换控制点</button>
        </details>
        <div class="actions">
          <button type="button" class="primary" :disabled="!readyToSolve" @click="solve">开始配准</button>
          <button v-if="running" type="button" :disabled="busy" @click="cancelJob">取消作业</button>
          <button v-if="job && (running || (job.status === 'succeeded' && !jobResult))" type="button"
            :disabled="busy" @click="resumePolling">刷新作业</button>
          <button v-if="job && job.status === 'succeeded' && !saved" type="button"
            :disabled="busy || !jobResult" @click="saveCalibration">保存配准记录</button>
        </div>
        <p v-if="job" class="hint" role="status">作业 {{ job.status }} · {{ job.stage || '等待处理' }} · {{ job.progress || 0 }}%</p>
        <p v-if="pointRows.length && !pointsComplete" class="hint">请补齐各点像素及坐标，并确认像素在图像范围内。</p>
        <p v-if="pointRows.length" class="hint">
          求解点 {{ solveCount }}/{{ config.minAnchorCount }} · 独立验证点 {{ validationCount }}/{{ config.minValidationCount }}（最低要求）
        </p>
      </div>
    </div>

    <div v-if="calibration" class="quality" aria-label="配准质量">
      <strong :class="calibration.status === 'pass' ? 'ok-text' : 'warn-text'">
        {{ calibrationStatus }} · {{ calibration.evidenceLevel || 'E0' }}
      </strong>
      <span>独立验证点 {{ calibration.validate?.count ?? 0 }}</span>
      <span>原图中位 {{ formatMetric(calibration.validate?.medianPx) }} px</span>
      <span>原图 P95 {{ formatMetric(calibration.validate?.p95Px) }} px</span>
      <span v-if="calibration.validate?.referenceMedianPx != null">
        {{ calibration.tolerance?.referenceWidth || 1920 }}px 宽折算 {{ formatMetric(calibration.validate.referenceMedianPx) }} / {{ formatMetric(calibration.validate.referenceP95Px) }} px
      </span>
      <small v-if="calibration.status !== 'pass'">当前结果仅供复核，人工尺寸和位置修正需要配准通过。</small>
    </div>

    <PhotoComparison v-if="active && ['compare', 'correct'].includes(step)"
      :photo-url="photoUrl" :photo-asset-id="assetId" :scene-document="sceneDocument"
      :scene-version="version" :calibration="comparisonCalibration"
      :default-mode="config.defaultCompareMode" :default-opacity="config.overlayOpacity"
      :capture-enabled="canEdit && Boolean(saved?.id) && !busy" @capture="saveComparison" />

    <details v-if="validationPoints.length">
      <summary>查看独立验证点误差</summary>
      <div class="table-scroll">
        <table>
          <thead><tr><th>点</th><th>照片像素 U/V</th><th>模型投影 U/V</th><th>误差 (px)</th></tr></thead>
          <tbody>
            <tr v-for="(point, index) in validationPoints" :key="index">
              <th scope="row">{{ index + 1 }}</th>
              <td>{{ point.pixel?.map(formatMetric).join(' / ') }}</td>
              <td>{{ point.projectedPixel?.map(formatMetric).join(' / ') }}</td>
              <td>{{ formatMetric(point.errorPx) }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </details>

    <form v-if="step === 'correct' && config.manualCorrectionEnabled && canEdit"
      class="correction" @submit.prevent="submitCorrection">
      <h3>按照片证据修正对象</h3>
      <p class="hint">配准记录 {{ saved?.id || '未保存' }} · 基线 {{ version || '未选择' }}</p>
      <p v-if="correctionBlock" class="feedback error">{{ correctionBlock }}</p>
      <div class="controls">
        <label>对象
          <select v-model="objectId" required :disabled="busy || Boolean(correctionBlock)">
            <option value="">选择设备或构件</option>
            <option v-for="item in sceneDocument?.objects || []" :key="item.id" :value="item.id">
              {{ item.source?.drawingNo ? item.source.drawingNo + ' · ' : '' }}{{ item.id }}
            </option>
          </select>
        </label>
        <label>修正字段
          <select v-model="field" :disabled="busy || Boolean(correctionBlock) || !editableFields.length">
            <option v-if="!editableFields.length" value="">选择对象后加载</option>
            <option v-for="item in editableFields" :key="item.key" :value="item.key">{{ item.label }}</option>
          </select>
        </label>
        <label>原值
          <output>{{ oldValue ?? '—' }}</output>
        </label>
        <label>新值
          <input v-model.number="newValue" type="number" step="any" required :disabled="busy || Boolean(correctionBlock)">
        </label>
      </div>
      <p v-if="selectedObject && !editableFields.length" class="hint">此对象模板没有可在照片工作台直接修正的字段。</p>
      <label>修正依据
        <textarea v-model.trim="reason" maxlength="500" rows="2" required
          placeholder="填写照片中核对的特征、设备位置或实测依据。" :disabled="busy || Boolean(correctionBlock)"></textarea>
      </label>
      <p v-if="validNumber(newValue) && newValue !== oldValue" class="hint">
        预览变更 {{ oldValue ?? '—' }} → {{ newValue }} {{ field === 'yawDeg' ? '°' : 'm' }}
      </p>
      <button class="primary" :disabled="Boolean(correctionBlock) || !canSubmit">确认并生成草稿</button>
    </form>

    <div class="history">
      <h3>此版本的配准记录</h3>
      <button type="button" :disabled="!version || busy || running" @click="loadHistory">刷新</button>
      <p v-if="!history.length" class="hint">该版本尚无保存记录。</p>
      <ul v-else>
        <li v-for="item in history" :key="item.id">
          <button type="button" :disabled="busy || running" :aria-pressed="saved?.id === item.id" @click="openHistory(item)">
            {{ item.evidenceLevel }} · {{ item.status }} · {{ formatMetric(item.medianPx) }} px
            · {{ formatDate(item.createdAt) }}
          </button>
        </li>
      </ul>
    </div>
    <div v-if="evidence.length" class="evidence">
      <h3>已保存的比对证据</h3>
      <ul>
        <li v-for="item in evidence" :key="item.id">
          <a :href="evidenceUrl(item)" target="_blank" rel="noopener">{{ modeLabel(item.mode) }} · {{ formatDate(item.createdAt) }}</a>
        </li>
      </ul>
    </div>
  </section>
</template>

<script setup>
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue';
import { apiRequest } from '../../api';
import PhotoComparison from './PhotoComparison.vue';

const props = defineProps({
  base: { type: String, required: true },
  sceneId: { type: String, required: true },
  versions: { type: Array, required: true },
  preferredVersion: { type: String, default: '' },
  config: { type: Object, required: true },
  configPath: { type: [Object, String], default: '' },
  canEdit: Boolean,
  active: Boolean
});
const emit = defineEmits(['corrected']);
const version = ref('');
const assets = ref([]);
const assetId = ref('');
const picker = ref(null);
const photoFile = ref(null);
const sceneDocument = shallowRef(null);
const imageSize = ref(null);
const pointRows = ref([]);
const selectedPoint = ref(null);
const pointJson = ref('');
const step = ref('calibrate');
const job = ref(null);
const jobResult = shallowRef(null);
const saved = shallowRef(null);
const history = ref([]);
const evidence = ref([]);
const error = ref('');
const notice = ref('');
const busy = ref(false);
const objectId = ref('');
const field = ref('yawDeg');
const newValue = ref('');
const reason = ref('');
let pointSequence = 0;
let pollTimer;
let unmounted = false;
let historySequence = 0;
let pollErrors = 0;
let lastSubmission;

const inputAxes = ['u', 'v', 'x', 'y', 'z'];
const fields = [
  { key: 'yawDeg', label: '朝向 (°)' },
  { key: 'position.x', label: '位置 X (m)' },
  { key: 'position.y', label: '标高 Y (m)' },
  { key: 'position.z', label: '位置 Z (m)' },
  { key: 'size.width', label: '宽度 (m)' },
  { key: 'size.length', label: '长度 (m)' },
  { key: 'size.height', label: '高度 (m)' }
];
const placementFields = ['yawDeg', 'position.x', 'position.y', 'position.z'];
const templateFields = {
  conveyor: ['position.x', 'position.z', 'size.width', 'size.length'],
  rack: placementFields,
  crane: [...placementFields, 'size.height', 'size.length'],
  placeholder: fields.map(item => item.key)
};
const terminal = new Set(['succeeded', 'failed', 'waiting_input', 'cancelled']);
const running = computed(() => Boolean(job.value && !terminal.has(job.value.status)));
const photoUrl = computed(() => assetId.value ? `${props.base}/assets/${encodeURIComponent(assetId.value)}/content` : '');
const query = computed(() => new URLSearchParams({ sceneId: props.sceneId, sceneVersion: version.value }));
const calibration = computed(() => saved.value?.calibration || saved.value?.result || jobResult.value?.calibration || null);
const comparisonCalibration = computed(() => calibration.value ? {
  calibration: calibration.value, id: saved.value?.id,
  sceneVersion: saved.value?.sceneVersion || jobResult.value?.sceneVersion,
  photoAssetId: saved.value?.photoAssetId || jobResult.value?.photoAssetId
} : null);
const validationPoints = computed(() => calibration.value?.points?.validate || []);
const calibrationStatus = computed(() => ({ pass: '配准通过', fail: '误差未达标', unverified: '未通过独立验证' }[calibration.value?.status] || '配准待核验'));
const pointsComplete = computed(() => pointRows.value.every(point =>
  pointInImage(point) && [point.x, point.y, point.z].every(validNumber)));
const solveCount = computed(() => pointRows.value.filter(point => point.kind === 'solve').length);
const validationCount = computed(() => pointRows.value.length - solveCount.value);
const readyToSolve = computed(() => props.canEdit && !busy.value && !running.value && version.value && assetId.value &&
  imageSize.value && pointsComplete.value && solveCount.value >= props.config.minAnchorCount &&
  validationCount.value >= props.config.minValidationCount);
const selectedObject = computed(() => sceneDocument.value?.objects?.find(item => item.id === objectId.value));
const editableFields = computed(() => {
  const allowed = templateFields[selectedObject.value?.kind] || [];
  return fields.filter(item => allowed.includes(item.key));
});
const oldValue = computed(() => field.value.split('.').reduce((value, segment) => value?.[segment], selectedObject.value));
const correctionBlock = computed(() => {
  if (!saved.value?.id) return '请先保存配准记录。';
  if (calibration.value?.status !== 'pass' || !['E1', 'E2'].includes(calibration.value?.evidenceLevel))
    return '此配准记录没有达到人工几何修正所需的验证条件。';
  if (version.value !== props.versions[0]?.version) return '此记录绑定的是历史版本。请对最新草稿重新配准再进行修正。';
  if (!sceneDocument.value) return '正在读取对应的场景版本。';
  return '';
});
const canSubmit = computed(() => !busy.value && Boolean(selectedObject.value) &&
  validNumber(oldValue.value) && validNumber(newValue.value) && newValue.value !== oldValue.value &&
  (!field.value.startsWith('size.') || newValue.value > 0) && reason.value.length > 0);

function validNumber(value) { return typeof value === 'number' && Number.isFinite(value); }
function formatMetric(value) { return validNumber(value) ? value.toFixed(2) : '—'; }
function formatDate(value) { return value ? new Date(value).toLocaleString('zh-CN', { hour12: false }) : '—'; }
function modeLabel(mode) { return { split: '并排', overlay: '叠加', photo: '照片', model: '模型' }[mode] || mode; }

function pointInImage(point) {
  return imageSize.value && validNumber(point.u) && validNumber(point.v) &&
    point.u >= 0 && point.v >= 0 && point.u < imageSize.value.width && point.v < imageSize.value.height;
}

function markerStyle(point) {
  return { left: `${point.u / imageSize.value.width * 100}%`, top: `${point.v / imageSize.value.height * 100}%` };
}

function addPoint(kind) {
  const point = { id: ++pointSequence, kind, u: '', v: '', x: '', y: '', z: '' };
  pointRows.value.push(point);
  selectedPoint.value = point.id;
  return pointRows.value.at(-1);
}

function removePoint(id) {
  pointRows.value = pointRows.value.filter(point => point.id !== id);
  if (selectedPoint.value === id) selectedPoint.value = pointRows.value.at(-1)?.id ?? null;
}

function readImageSize(event) {
  const { naturalWidth: width, naturalHeight: height } = event.currentTarget;
  imageSize.value = { width, height };
}
function imageFailed() {
  imageSize.value = null;
  error.value = '无法读取照片，请确认文件或访问权限。';
}

function pickPixel(event) {
  if (!props.canEdit || busy.value || running.value || !imageSize.value) return;
  const bounds = event.currentTarget.getBoundingClientRect();
  const point = pointRows.value.find(item => item.id === selectedPoint.value) || addPoint('solve');
  point.u = Math.min(imageSize.value.width - 1, Math.max(0, (event.clientX - bounds.left) * imageSize.value.width / bounds.width));
  point.v = Math.min(imageSize.value.height - 1, Math.max(0, (event.clientY - bounds.top) * imageSize.value.height / bounds.height));
  point.u = Math.round(point.u * 100) / 100;
  point.v = Math.round(point.v * 100) / 100;
}

function importPoints() {
  error.value = '';
  try {
    const data = JSON.parse(pointJson.value);
    const rows = [];
    for (const [key, kind] of [['solvePoints', 'solve'], ['validatePoints', 'validate']]) {
      const points = data[key] ?? [];
      if (!Array.isArray(points) || points.length > 100) throw new Error();
      for (const point of points) {
        if (point.pixel?.length !== 2 || point.world?.length !== 3 ||
            ![...point.pixel, ...point.world].every(validNumber)) throw new Error();
        const [u, v] = point.pixel;
        const [x, y, z] = point.world;
        rows.push({ id: ++pointSequence, kind, u, v, x, y, z });
      }
    }
    pointRows.value = rows;
    selectedPoint.value = rows[0]?.id ?? null;
  } catch {
    error.value = '控制点格式错误。每类最多 100 点，每个点需要 2 个像素坐标和 3 个世界坐标。';
  }
}

const post = (path, body) => apiRequest(`${props.base}${path}`, {
  method: 'POST', ...(body ? { body: JSON.stringify(body) } : {})
});

async function loadAssets() {
  try {
    const items = await apiRequest(`${props.base}/assets`);
    assets.value = items.filter(item => item.kind === 'photo');
  } catch (exception) { error.value = exception.message; }
}

async function uploadPhoto() {
  busy.value = true;
  error.value = '';
  try {
    const form = new FormData();
    form.append('kind', 'photo');
    form.append('file', photoFile.value);
    const asset = await apiRequest(`${props.base}/assets`, { method: 'POST', body: form });
    assets.value = [asset, ...assets.value.filter(item => item.id !== asset.id)];
    assetId.value = asset.id;
    if (picker.value) picker.value.value = '';
    photoFile.value = null;
    notice.value = `已选择照片 ${asset.displayName}。`;
  } catch (exception) { error.value = exception.message; }
  finally { busy.value = false; }
}

function collectPoints(kind) {
  return pointRows.value.filter(point => point.kind === kind).map(point => ({
    pixel: [point.u, point.v], world: [point.x, point.y, point.z]
  }));
}

async function solve() {
  if (!readyToSolve.value) return;
  busy.value = true;
  error.value = '';
  notice.value = '';
  saved.value = null;
  jobResult.value = null;
  try {
    job.value = await post('/photo-jobs', {
      photoAssetId: assetId.value, sceneId: props.sceneId, sceneVersion: version.value,
      image: { ...imageSize.value, pixelSpace: 'exif-oriented' },
      solvePoints: collectPoints('solve'), validatePoints: collectPoints('validate')
    });
    pollErrors = 0;
    schedulePoll(job.value.id);
  } catch (exception) { error.value = exception.message; }
  finally { busy.value = false; }
}

function schedulePoll(id) {
  clearTimeout(pollTimer);
  if (unmounted) return;
  pollTimer = setTimeout(async () => {
    try {
      const current = await apiRequest(`${props.base}/jobs/${encodeURIComponent(id)}`);
      if (unmounted || job.value?.id !== id) return;
      if (pollErrors) error.value = '';
      pollErrors = 0;
      job.value = current;
      if (current.status === 'succeeded') {
        const result = await apiRequest(`${props.base}/jobs/${encodeURIComponent(id)}/output`);
        if (!unmounted && job.value?.id === id) jobResult.value = result;
      } else if (!terminal.has(current.status)) {
        schedulePoll(id);
      } else if (current.status !== 'cancelled') {
        let detail = current.error;
        if (typeof detail === 'string') {
          try { detail = JSON.parse(detail); } catch { /* keep plain-text errors */ }
        }
        error.value = detail?.detail || detail?.message || (typeof detail === 'string' ? detail : '') ||
          `配准作业 ${current.status}，请检查控制点。`;
      }
    } catch (exception) {
      if (unmounted || job.value?.id !== id) return;
      error.value = exception.message;
      if (++pollErrors < 5 && ![401, 403, 404].includes(exception.status)) schedulePoll(id);
    }
  }, 1100);
}

function resumePolling() {
  pollErrors = 0;
  schedulePoll(job.value.id);
}

async function cancelJob() {
  if (!job.value || busy.value) return;
  busy.value = true;
  try {
    job.value = await post(`/jobs/${encodeURIComponent(job.value.id)}/cancel`);
    schedulePoll(job.value.id);
  } catch (exception) { error.value = exception.message; }
  finally { busy.value = false; }
}

async function saveCalibration() {
  if (busy.value || !jobResult.value || saved.value) return;
  busy.value = true;
  error.value = '';
  try {
    const record = await post('/photo-calibrations', { jobId: job.value.id, sceneId: props.sceneId, sceneVersion: version.value });
    saved.value = { ...record, calibration: record.calibration || jobResult.value.calibration };
    notice.value = '已保存配准记录。';
    await loadHistory();
  } catch (exception) { error.value = exception.message; }
  finally { busy.value = false; }
}

async function loadHistory() {
  const sequence = ++historySequence;
  if (!version.value) { history.value = []; return; }
  try {
    const items = await apiRequest(`${props.base}/photo-calibrations?${query.value}`);
    if (sequence === historySequence) history.value = items;
  } catch (exception) {
    if (sequence === historySequence) error.value = exception.message;
  }
}

async function openHistory(item) {
  busy.value = true;
  error.value = '';
  try {
    const record = await apiRequest(`${props.base}/photo-calibrations/${encodeURIComponent(item.id)}`);
    assetId.value = record.photoAssetId || '';
    resetResult();
    saved.value = record;
    step.value = 'compare';
  } catch (exception) { error.value = exception.message; }
  finally { busy.value = false; }
}

function evidenceUrl(item) {
  return item.contentUrl || `${props.base}/assets/${encodeURIComponent(item.assetId)}/content`;
}

async function loadEvidence(calibrationId) {
  evidence.value = [];
  if (!calibrationId) return;
  try {
    const items = await apiRequest(`${props.base}/photo-evidence?${new URLSearchParams({ calibrationId })}`);
    if (saved.value?.id === calibrationId) evidence.value = items;
  } catch (exception) {
    if (saved.value?.id === calibrationId) error.value = exception.message;
  }
}

async function saveComparison({ blob, mode, opacity, calibrationId }) {
  if (busy.value || !saved.value || calibrationId !== saved.value.id) return;
  busy.value = true;
  error.value = '';
  try {
    const form = new FormData();
    form.append('file', blob, 'photo-comparison.png');
    form.append('calibrationId', calibrationId);
    form.append('mode', mode);
    form.append('opacity', String(opacity));
    await apiRequest(`${props.base}/photo-evidence`, { method: 'POST', body: form });
    notice.value = '已保存比对证据。';
    await loadEvidence(calibrationId);
  } catch (exception) { error.value = exception.message; }
  finally { busy.value = false; }
}

async function submitCorrection() {
  if (correctionBlock.value || !canSubmit.value) return;
  busy.value = true;
  error.value = '';
  try {
    const payload = {
      calibrationId: saved.value.id, sceneId: props.sceneId, baseVersion: version.value,
      objectId: objectId.value, field: field.value, after: newValue.value, reason: reason.value
    };
    const signature = JSON.stringify(payload);
    if (lastSubmission?.signature !== signature) {
      lastSubmission = { signature, key: `photo-${Date.now()}-${Math.random().toString(36).slice(2)}` };
    }
    const result = await post('/photo-corrections', { ...payload, idempotencyKey: lastSubmission.key });
    const corrected = result.info?.version || result.resultVersion;
    notice.value = `已生成草稿 ${corrected}。配准记录仍与原版本关联。`;
    emit('corrected', corrected);
    reason.value = '';
  } catch (exception) { error.value = exception.message; }
  finally { busy.value = false; }
}

function resetResult() {
  clearTimeout(pollTimer);
  job.value = null;
  jobResult.value = null;
  saved.value = null;
}

watch(() => props.versions, items => {
  if (items.some(item => item.version === version.value)) return;
  version.value = items.find(item => item.version === props.preferredVersion)?.version || items[0]?.version || '';
}, { immediate: true });
watch(version, async (value, _, onCleanup) => {
  const controller = new AbortController();
  onCleanup(() => controller.abort());
  resetResult();
  history.value = [];
  sceneDocument.value = null;
  objectId.value = '';
  pointRows.value = [];
  selectedPoint.value = null;
  step.value = 'calibrate';
  loadHistory();
  if (!value) return;
  try {
    const detail = await apiRequest(`${props.base}/scenes/${encodeURIComponent(value)}?${query.value}`, { signal: controller.signal });
    if (!controller.signal.aborted) sceneDocument.value = detail.sceneDocument;
  } catch (exception) {
    if (!controller.signal.aborted) error.value = exception.message;
  }
}, { immediate: true });
watch(assetId, () => {
  imageSize.value = null;
  pointRows.value = [];
  selectedPoint.value = null;
  if (saved.value?.photoAssetId !== assetId.value) {
    resetResult();
    step.value = 'calibrate';
  }
});
watch(editableFields, allowed => {
  if (!allowed.some(item => item.key === field.value)) field.value = allowed[0]?.key || '';
});
watch([objectId, field, oldValue], () => { newValue.value = oldValue.value ?? ''; });
watch(() => saved.value?.id, loadEvidence);
onMounted(loadAssets);
onBeforeUnmount(() => {
  unmounted = true;
  clearTimeout(pollTimer);
});
</script>

<style scoped>
.photo-workbench { display: grid; gap: 16px; padding: 20px; border: 1px solid #c8d8e8; border-radius: 12px; background: #fff; color: #24384f; }
.photo-heading, .controls, .upload, .actions, .photo-tabs, .quality, .history ul { display: flex; gap: 12px; flex-wrap: wrap; align-items: flex-end; }
.photo-heading { justify-content: space-between; align-items: baseline; }
h2, h3, p { margin: 0; }
h2 { font-size: 20px; }
h3 { font-size: 15px; }
.photo-heading p, .hint, .quality small { margin-top: 6px; color: #526a81; font-size: 13px; }
a { color: #1266ad; font-size: 14px; }
label { display: grid; gap: 5px; font-size: 13px; font-weight: 600; min-width: 0; }
input, textarea, select, button, output { padding: 7px 9px; border: 1px solid #bdcedf; border-radius: 6px; font: inherit; color: inherit; background: #fff; }
textarea { width: 100%; box-sizing: border-box; }
select { max-width: min(360px, 100%); }
button { cursor: pointer; font-size: 13px; }
button:disabled { cursor: default; opacity: .55; }
.primary, .current { background: #1e67a7; border-color: #1e67a7; color: #fff; }
.photo-tabs { padding: 0 0 12px; border-bottom: 1px solid #e0e9f0; }
.calibration-grid { display: grid; grid-template-columns: minmax(260px, 1fr) minmax(330px, 1.15fr); gap: 18px; }
.image-pane, .anchor-pane { min-width: 0; }
.image-frame { position: relative; width: fit-content; max-width: 100%; overflow: hidden; background: #e9f0f6; border-radius: 8px; }
.image-frame img { display: block; max-width: 100%; height: auto; image-orientation: from-image; cursor: crosshair; }
.image-marker { position: absolute; transform: translate(-50%, -50%); pointer-events: none; display: grid; place-items: center; width: 23px; height: 23px; border: 1px solid #fff; border-radius: 50%; color: #fff; background: #155fa1; font-size: 12px; }
.image-marker.validate { background: #9f4f09; }
.image-marker.selected { outline: 2px solid #fff; }
.empty { display: grid; min-height: 150px; place-items: center; background: #edf3f9; border-radius: 8px; font-size: 14px; }
.anchor-pane, .correction { display: grid; gap: 10px; align-content: start; }
.anchor-import { font-size: 13px; }
.anchor-import label, .anchor-import button { margin-top: 8px; }
.table-scroll { overflow: auto; max-height: 370px; }
table { width: 100%; border-collapse: collapse; font-size: 12px; }
td, th { padding: 4px; border-bottom: 1px solid #e0e9f0; text-align: left; white-space: nowrap; }
td input { width: 64px; box-sizing: border-box; }
tr.active { background: #edf5ff; }
th button.validate { color: #8c460a; }
.feedback, .quality { padding: 10px 12px; border: 1px solid #ccdbe7; border-radius: 8px; background: #f4f8fb; font-size: 13px; }
.feedback.error { background: #fff1e7; color: #823d1d; }
.success, .ok-text { color: #14674b; }
.warn-text { color: #8c460a; }
.quality { align-items: baseline; gap: 8px 16px; }
.quality small { width: 100%; }
.correction { padding: 14px; background: #f2f7fc; border-radius: 8px; }
.correction > button { justify-self: start; }
.history { display: flex; flex-wrap: wrap; align-items: center; gap: 10px; border-top: 1px solid #e0e9f0; padding-top: 12px; }
.history ul, .history p, .evidence ul { width: 100%; margin: 0; padding: 0; list-style: none; }
.evidence ul { margin-top: 8px; display: flex; gap: 12px; flex-wrap: wrap; }
.history button[aria-pressed="true"] { border-color: #1e67a7; background: #eef6ff; }
@media (max-width: 970px) { .calibration-grid { grid-template-columns: 1fr; } }
</style>
