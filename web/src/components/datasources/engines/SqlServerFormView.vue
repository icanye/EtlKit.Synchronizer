<script setup lang="ts">
import BaseConnectionFields from '../BaseConnectionFields.vue';
import CommonDriverCollapse from '../CommonDriverCollapse.vue';
import type { SqlServerFormModel } from '../engineFormModel';

/** SQL Server 专属数据源参数视图（绑定独立的 SqlServerFormModel 实例） */
defineProps<{
  model: SqlServerFormModel;
  isEditMode: boolean;
  editingHasPassword: boolean;
  existingDataSourceId?: string | null;
}>();

const emit = defineEmits<{ 'validation-change': [hasErrors: boolean] }>();
</script>

<template>
  <div class="engine-form-view">
    <BaseConnectionFields
      :model="model"
      :is-edit-mode="isEditMode"
      :editing-has-password="editingHasPassword"
      :existing-data-source-id="existingDataSourceId"
    />
    <CommonDriverCollapse :model="model" @extra-params-validation="(v) => emit('validation-change', v)" />
  </div>
</template>

<style scoped>
.engine-form-view { display: flex; flex-direction: column; gap: 14px; }
</style>
