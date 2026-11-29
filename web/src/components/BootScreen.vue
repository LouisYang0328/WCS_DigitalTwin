<template>
  <div id="boot" :aria-hidden="engineLoadError ? undefined : true">
    <div class="boot-mark"></div>
    <div class="boot-text">WCS 数字孪生</div>
    <template v-if="engineLoadError">
      <div class="boot-sub" role="alert">{{ engineLoadError }}</div>
      <button class="boot-reload" type="button" @click="reload">刷新页面</button>
    </template>
    <template v-else>
      <div class="boot-sub">正在加载三维现场</div>
      <div class="boot-bar"><i></i></div>
    </template>
  </div>
</template>

<script setup>
import { engineLoadError } from '../engine/load-engine';

const reload = () => window.location.reload();
</script>

<style scoped>
.boot-reload {
  border: 1px solid #6095a3;
  border-radius: 6px;
  background: #203a45;
  color: #e3f3f8;
  padding: 7px 14px;
  margin-top: 6px;
  cursor: pointer;
}
.boot-reload:focus-visible { outline: 2px solid #a5e9f5; outline-offset: 3px; }
</style>
