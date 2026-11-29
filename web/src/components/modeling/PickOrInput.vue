<template>
  <div class="pick-or-input">
    <select :value="current" :disabled="disabled" @change="onChange">
      <option v-for="item in options" :key="item.value" :value="item.value">{{ item.label }}</option>
      <option :value="CUSTOM">{{ customLabel }}</option>
    </select>
    <input v-if="current === CUSTOM" :value="modelValue" :disabled="disabled" :placeholder="placeholder"
      spellcheck="false" @input="onInput">
  </div>
</template>

<script setup>
import { computed, ref, watch } from 'vue';

// 候选下拉 + 「手动输入…」：模型名随厂商版本演进，候选只是常用推荐，必须保留手输出口。
const CUSTOM = '__custom__';
const props = defineProps({
  modelValue: { type: String, default: '' },
  options: { type: Array, default: () => [] },
  disabled: { type: Boolean, default: false },
  placeholder: { type: String, default: '' },
  customLabel: { type: String, default: '手动输入…' }
});
const emit = defineEmits(['update:modelValue']);

const forcedCustom = ref(false);
const isOption = value => props.options.some(item => item.value === value);
const current = computed(() => (!forcedCustom.value && isOption(props.modelValue)) ? props.modelValue : CUSTOM);

// 外部把值改成某个候选（如切换服务商自动填充）时退出手动模式，回到下拉选中态。
watch(() => props.modelValue, value => {
  if (forcedCustom.value && value !== '' && isOption(value)) forcedCustom.value = false;
});

function onChange(event) {
  const value = event.target.value;
  if (value === CUSTOM) {
    forcedCustom.value = true;
    // 进入手输时若当前是候选之一，清空以便输入新值（留空项本身不重复触发）。
    if (isOption(props.modelValue) && props.modelValue !== '') emit('update:modelValue', '');
    return;
  }
  forcedCustom.value = false;
  emit('update:modelValue', value);
}

function onInput(event) {
  emit('update:modelValue', event.target.value);
}
</script>

<style scoped>
.pick-or-input { display: flex; flex-direction: column; gap: 6px; }
.pick-or-input select, .pick-or-input input {
  width: 100%;
  padding: 7px 10px;
  border: 1px solid #d8e1e5;
  border-radius: 7px;
  font-size: 13px;
  background: #fff;
  color: inherit;
}
.pick-or-input select:disabled, .pick-or-input input:disabled { background: #f2f5f7; color: #7b8f99; }
</style>
