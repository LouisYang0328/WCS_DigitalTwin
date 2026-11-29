<template>
  <div ref="host" class="dashboard-chart" :class="hostClass" :role="label ? 'img' : undefined" :aria-label="label || undefined">
    <span v-if="unavailable" class="dashboard-chart-message">图表暂不可用</span>
  </div>
</template>

<script setup>
import { onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { loadEcharts } from '../charts/load-echarts';

const props = defineProps({
  builder: { type: Function, required: true },
  data: { type: Object, default: null },
  options: { type: Object, default: () => ({}) },
  hostClass: { type: String, default: 'chart' },
  label: { type: String, default: '' }
});

const host = ref(null);
const unavailable = ref(false);
let chart = null;
let echartsLib = null;
let observer = null;
let disposed = false;
let resetOptions = true;
let hasSeries = false;

function draw() {
  if (!echartsLib || disposed || !host.value) return;
  const { clientWidth: width, clientHeight: height } = host.value;
  if (!width || !height) return;
  if (!chart) chart = echartsLib.init(host.value, null, { renderer: 'canvas' });
  if (chart.getWidth() !== width || chart.getHeight() !== height) chart.resize({ width, height });
  const option = props.builder(echartsLib, props.data, { width, height }, props.options);
  const nextHasSeries = Boolean(option?.series?.length);
  if (option) chart.setOption(option, { notMerge: resetOptions || nextHasSeries !== hasSeries });
  else chart.clear();
  hasSeries = nextHasSeries;
  resetOptions = false;
}

onMounted(async () => {
  echartsLib = await loadEcharts();
  if (disposed || !host.value) return;
  if (!echartsLib) {
    unavailable.value = true;
    return;
  }
  draw();
  if (typeof ResizeObserver === 'function') {
    observer = new ResizeObserver(draw);
    observer.observe(host.value);
  }
});

watch(() => props.data, draw, { flush: 'post' });
watch([() => props.builder, () => props.options], () => {
  resetOptions = true;
  draw();
}, { deep: true, flush: 'post' });

onBeforeUnmount(() => {
  disposed = true;
  if (observer) observer.disconnect();
  if (chart) chart.dispose();
  chart = null;
});
</script>

<style scoped>
.dashboard-chart { position: relative; }

.dashboard-chart-message {
  position: absolute;
  inset: 0;
  display: grid;
  place-items: center;
  color: #9aadc6;
  font-size: .8rem;
}
</style>
