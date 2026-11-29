<template>
  <section class="demo-overview">
    <header>
      <h1>{{ capabilities?.name || '演示库' }} · 项目概览</h1>
      <p>定制页面示例:数据来自当前项目的遥测接口,与默认项目互不可见。</p>
    </header>
    <div class="cards">
      <article class="card">
        <h2>设备总数</h2>
        <strong>{{ devices.length }}</strong>
      </article>
      <article class="card">
        <h2>已连接</h2>
        <strong>{{ devices.filter(d => d.isConnected).length }}</strong>
      </article>
      <article class="card">
        <h2>模板</h2>
        <strong>{{ capabilities?.template || '无' }}</strong>
      </article>
    </div>
    <table v-if="devices.length">
      <thead><tr><th>设备</th><th>状态</th><th>最近读取</th></tr></thead>
      <tbody>
        <tr v-for="device in devices" :key="device.id">
          <td>{{ device.name }}</td>
          <td>{{ device.state }}</td>
          <td>{{ device.lastReadAt || '—' }}</td>
        </tr>
      </tbody>
    </table>
    <p v-else class="empty">当前项目还没有设备连接。可在「设备连接」页添加,或回到默认项目查看演示设备。</p>
  </section>
</template>

<script setup>
import { computed, onMounted, ref } from 'vue';
import { apiRequest } from '../../../api';
import { project } from '../../../store/project';

const capabilities = computed(() => project.capabilities);
const devices = ref([]);

onMounted(async () => {
  try {
    devices.value = await apiRequest(`/api/telemetry/devices?project=${encodeURIComponent(project.code)}`);
  } catch (_) {
    devices.value = [];
  }
});
</script>

<style scoped>
.demo-overview { max-width: 880px; margin: 0 auto; padding: 36px 24px; color: #29414d; }
.demo-overview h1 { font-size: 20px; margin: 0 0 6px; }
.demo-overview header p { font-size: 13px; color: #5c7079; margin: 0 0 24px; }
.cards { display: flex; gap: 14px; margin-bottom: 24px; }
.card { flex: 1; background: #fff; border: 1px solid #d8e1e5; border-radius: 12px; padding: 16px 18px; }
.card h2 { font-size: 12px; color: #5c7079; font-weight: 400; margin: 0 0 8px; }
.card strong { font-size: 22px; }
table { width: 100%; border-collapse: collapse; background: #fff; border: 1px solid #d8e1e5; border-radius: 12px; overflow: hidden; font-size: 13px; }
th, td { text-align: left; padding: 9px 14px; border-bottom: 1px solid #edf1f3; }
th { background: #f4f7f9; font-weight: 500; }
.empty { font-size: 13px; color: #5c7079; }
</style>
