<template>
  <section class="photo-comparison" aria-label="照片同视角比对">
    <p v-if="!photoUrl" class="comparison-note">选择照片后即可查看现场图片。</p>
    <template v-else>
      <div class="comparison-toolbar">
        <div class="comparison-modes" role="group" aria-label="比对方式">
          <button v-for="option in modes" :key="option.value" type="button"
            :aria-pressed="activeMode === option.value" :disabled="option.value !== 'photo' && !modelUrl"
            @click="mode = option.value">{{ option.label }}</button>
        </div>
        <label v-if="activeMode === 'overlay'" class="comparison-opacity">
          模型透明度
          <input v-model.number="opacity" type="range" min="0" max="1" step="0.05" />
          <span>{{ Math.round(opacity * 100) }}%</span>
        </label>
        <button v-if="captureEnabled && calibrationId" type="button" :disabled="!modelUrl || capturing"
          @click="capture">{{ capturing ? '正在生成…' : '生成比对证据' }}</button>
      </div>

      <p v-if="qualityNote" class="comparison-warning" role="status">{{ qualityNote }}</p>
      <p v-if="busy" class="comparison-note" role="status">正在生成同视角模型图…</p>
      <p v-if="renderError" class="comparison-warning" role="status">{{ renderError }}</p>
      <p v-else-if="!calibration" class="comparison-note">选择已配准的记录后可对比同视角模型。</p>

      <div class="comparison-images" :class="{ 'is-split': activeMode === 'split' }">
        <figure v-if="activeMode !== 'model'" class="comparison-figure">
          <div class="comparison-image">
            <img :src="photoUrl" alt="现场照片" />
            <img v-if="activeMode === 'overlay'" class="comparison-overlay" :src="modelUrl"
              :style="{ opacity }" alt="同视角模型叠加层" />
          </div>
          <figcaption>{{ activeMode === 'overlay' ? '现场照片与同视角模型' : '现场照片' }}</figcaption>
        </figure>
        <figure v-if="activeMode === 'model' || activeMode === 'split'" class="comparison-figure">
          <div class="comparison-image"><img :src="modelUrl" alt="同视角模型" /></div>
          <figcaption>同视角模型</figcaption>
        </figure>
      </div>

      <p v-if="modelUrl" class="comparison-note">模型使用草稿中的静态机构位置。</p>
      <details v-if="modelWarnings.length" class="comparison-warning">
        <summary>模型装配有 {{ modelWarnings.length }} 项提示</summary>
        <ul><li v-for="(warning, index) in modelWarnings" :key="index">{{ warning }}</li></ul>
      </details>
      <p v-if="captureError" class="comparison-warning" role="alert">{{ captureError }}</p>
    </template>
  </section>
</template>

<script setup>
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { canvasPng, comparisonCamera, imageSize, renderPhotoView } from './photo-comparison-renderer.js';

const props = defineProps({
  photoUrl: { type: String, default: '' },
  photoAssetId: { type: String, default: '' },
  sceneDocument: { type: Object, default: null },
  sceneVersion: { type: String, default: '' },
  calibration: { type: Object, default: null },
  defaultMode: { type: String, default: 'split' },
  defaultOpacity: { type: Number, default: 0.5 },
  captureEnabled: { type: Boolean, default: false }
});
const emit = defineEmits(['capture']);

const modes = [
  { value: 'photo', label: '照片' }, { value: 'model', label: '模型' },
  { value: 'split', label: '并排' }, { value: 'overlay', label: '叠加' }
];
const mode = ref('split');
const opacity = ref(0.5);
const modelUrl = ref('');
const busy = ref(false);
const capturing = ref(false);
const renderError = ref('');
const captureError = ref('');
const modelWarnings = ref([]);
const activeMode = computed(() => modelUrl.value ? mode.value : 'photo');
const calibrationResult = computed(() => props.calibration?.calibration || props.calibration?.result || props.calibration);
const calibrationId = computed(() => props.calibration?.id);
const qualityNote = computed(() => {
  if (!props.calibration) return '';
  const status = props.calibration.status ?? calibrationResult.value?.status;
  if (status === 'pass') return '';
  return status === 'fail' || status === 'degenerate'
    ? '独立验证未通过，模型图仅供检查配准。'
    : '配准尚未通过独立验证，模型图仅供检查配准。';
});

let photoImage;
let renderRequest;

watch(() => props.defaultMode, value => {
  const configured = value === 'side-by-side' ? 'split' : value;
  mode.value = modes.some(option => option.value === configured) ? configured : 'split';
}, { immediate: true });
watch(() => props.defaultOpacity, value => {
  opacity.value = Number.isFinite(value) ? Math.max(0, Math.min(1, value)) : 0.5;
}, { immediate: true });

function clearModel() {
  if (modelUrl.value) URL.revokeObjectURL(modelUrl.value);
  modelUrl.value = '';
  modelWarnings.value = [];
}

async function loadImage(url, message) {
  const image = new Image();
  image.src = url;
  try {
    await image.decode();
    return image;
  } catch {
    throw new Error(message);
  }
}

async function refresh() {
  renderRequest?.abort();
  const request = new AbortController();
  renderRequest = request;
  clearModel();
  photoImage = null;
  renderError.value = '';
  captureError.value = '';
  busy.value = false;
  if (!props.photoUrl) return;

  try {
    const image = await loadImage(props.photoUrl, '无法打开这张照片。');
    request.signal.throwIfAborted();
    photoImage = image;
    if (!props.calibration) return;
    const result = calibrationResult.value;
    const version = props.calibration.sceneVersion ?? result.sceneVersion;
    const photoId = props.calibration.photoAssetId ?? result.photoAssetId ?? result.photoId;
    if (!props.sceneDocument || !props.sceneVersion || version !== props.sceneVersion ||
        !props.photoAssetId || photoId !== props.photoAssetId) {
      throw new Error('配准记录与当前照片或场景版本不匹配。');
    }
    const camera = comparisonCamera(result.camera, image.naturalWidth, image.naturalHeight);
    busy.value = true;
    const rendered = await renderPhotoView(props.sceneDocument, camera, request.signal);
    request.signal.throwIfAborted();
    modelUrl.value = URL.createObjectURL(rendered.blob);
    modelWarnings.value = rendered.warnings;
  } catch (error) {
    if (!request.signal.aborted) renderError.value = error?.message || '同视角渲染失败。';
  } finally {
    if (!request.signal.aborted) busy.value = false;
  }
}

onMounted(refresh);
watch(() => [props.photoUrl, props.photoAssetId, props.sceneDocument, props.sceneVersion, props.calibration], refresh);
onBeforeUnmount(() => {
  renderRequest?.abort();
  clearModel();
});

async function capture() {
  if (!photoImage || !modelUrl.value || !calibrationId.value || capturing.value) return;
  const request = renderRequest;
  const image = photoImage;
  const model = modelUrl.value;
  const snapshot = { mode: activeMode.value, opacity: opacity.value, calibrationId: calibrationId.value,
    sceneVersion: props.sceneVersion, photoAssetId: props.photoAssetId };
  captureError.value = '';
  capturing.value = true;
  try {
    const modelImage = snapshot.mode === 'photo' ? null : await loadImage(model, '无法读取模型图。');
    request.signal.throwIfAborted();
    const split = snapshot.mode === 'split';
    const [width, height] = imageSize(image.naturalWidth, image.naturalHeight, split ? 960 : 1920);
    const canvas = document.createElement('canvas');
    canvas.width = split ? 2 * width : width;
    canvas.height = height;
    const context = canvas.getContext('2d');
    if (!context) throw new Error('当前浏览器无法生成比对证据。');
    if (snapshot.mode !== 'model') context.drawImage(image, 0, 0, width, height);
    if (modelImage) {
      if (snapshot.mode === 'overlay') context.globalAlpha = snapshot.opacity;
      context.drawImage(modelImage, split ? width : 0, 0, width, height);
    }
    const blob = await canvasPng(canvas);
    request.signal.throwIfAborted();
    emit('capture', { ...snapshot, blob });
  } catch (error) {
    if (!request.signal.aborted) captureError.value = error?.message || '比对证据生成失败。';
  } finally {
    capturing.value = false;
  }
}
</script>

<style scoped>
.photo-comparison { display: grid; gap: 10px; min-width: 0; }
.comparison-toolbar, .comparison-modes, .comparison-opacity { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.comparison-toolbar button { cursor: pointer; border: 1px solid #9baaba66; border-radius: 5px; padding: 6px 10px; background: transparent; color: inherit; font: inherit; }
.comparison-toolbar button[aria-pressed="true"] { border-color: #4086d9; background: #4086d923; }
.comparison-toolbar button:disabled { cursor: default; opacity: .5; }
.comparison-opacity, .comparison-note, .comparison-warning, .comparison-figure figcaption { font-size: .85rem; }
.comparison-note { margin: 0; opacity: .75; }
.comparison-warning { margin: 0; border-left: 3px solid #c47c17; padding: 6px 10px; background: #e39a1920; }
.comparison-warning ul { max-height: 10rem; overflow: auto; margin: 6px 0 0; padding-left: 20px; }
.comparison-images { display: grid; gap: 10px; grid-template-columns: minmax(0, 1fr); max-width: 920px; }
.comparison-images.is-split { grid-template-columns: repeat(2, minmax(0, 1fr)); }
.comparison-figure { margin: 0; min-width: 0; }
.comparison-figure figcaption { padding: 4px 0; }
.comparison-image { position: relative; background: #243349; border-radius: 6px; overflow: hidden; }
.comparison-image img { display: block; width: 100%; image-orientation: from-image; }
.comparison-image .comparison-overlay { position: absolute; inset: 0; width: 100%; height: 100%; }
@media (max-width: 620px) {
  .comparison-images.is-split { grid-template-columns: minmax(0, 1fr); }
}
</style>
