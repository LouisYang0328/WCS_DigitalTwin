<template>
  <div class="custom-page-host">
    <component :is="resolved" v-if="resolved" />
    <main v-else class="custom-missing">
      <h1>定制页面不存在</h1>
      <p>项目 <code>{{ route.params.code }}</code> 没有注册页面组件 <code>{{ route.params.pageKey }}</code>。
        在 <code>web/src/projects/{{ route.params.code }}/pages/{{ route.params.pageKey }}.vue</code> 创建组件,
        并在项目主题的 customPages 中声明。</p>
      <router-link :to="projectPath(String(route.params.code || 'default'))">返回三维现场</router-link>
    </main>
  </div>
</template>

<script setup>
import { computed, defineAsyncComponent } from 'vue';
import { useRoute } from 'vue-router';
import { resolveCustomPage } from '../custom-pages';
import { project, projectPath } from '../store/project';

const route = useRoute();
const resolved = computed(() => {
  const loader = resolveCustomPage(String(route.params.code || ''), String(route.params.pageKey || ''));
  return loader ? defineAsyncComponent(loader) : null;
});
</script>

<style scoped>
/* 顶部 64px 偏移由 App.vue 的 .workbench-view 统一提供；这里只负责背景与最小高度，
   不能再自己 fixed inset，否则会与统一偏移叠加成 128px。 */
.custom-page-host { min-height: 100%; background: #f4f7f9; }
.custom-missing { max-width: 560px; margin: 80px auto; padding: 32px; background: #fff; border: 1px solid #d8e1e5; border-radius: 12px; color: #29414d; }
.custom-missing h1 { font-size: 18px; margin: 0 0 12px; }
.custom-missing p { font-size: 13px; line-height: 1.7; color: #5c7079; }
.custom-missing code { background: #eef3f5; padding: 1px 5px; border-radius: 4px; }
.custom-missing a { color: #247d91; }
</style>
