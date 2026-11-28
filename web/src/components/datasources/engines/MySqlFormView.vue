<script setup lang="ts">
import { computed } from 'vue';
import { NAlert, NCollapseItem, NSwitch } from 'naive-ui';
import { useAuthStore } from '@/stores/auth';
import BaseConnectionFields from '../BaseConnectionFields.vue';
import CommonDriverCollapse from '../CommonDriverCollapse.vue';
import type { MySqlFormModel } from '../engineFormModel';

/**
 * MySQL 专属数据源参数视图（绑定独立的 MySqlFormModel 实例）：
 * 包含受控折叠的 LOCAL INFILE 安全门控开关与宿主机文件读取风险警示（仅 Admin 可开启）。
 */
defineProps<{
  model: MySqlFormModel;
  isEditMode: boolean;
  editingHasPassword: boolean;
  existingDataSourceId?: string | null;
}>();

const emit = defineEmits<{ 'validation-change': [hasErrors: boolean] }>();
const authStore = useAuthStore();
const isAdmin = computed(() => authStore.isAdmin);
</script>

<template>
  <div class="engine-form-view">
    <BaseConnectionFields
      :model="model"
      :is-edit-mode="isEditMode"
      :editing-has-password="editingHasPassword"
      :existing-data-source-id="existingDataSourceId"
    />
    <CommonDriverCollapse :model="model" @extra-params-validation="(v) => emit('validation-change', v)">
      <template #extra-panels>
        <NCollapseItem name="mysqlInfile" title="MySQL 高速导入门控 (LOCAL INFILE)">
          <div class="mysql-infile__row">
            <div>
              <div class="mysql-infile__label">授信启用 AllowLoadLocalInfile</div>
              <div class="muted-text">
                {{
                  isAdmin
                    ? '默认关闭，直接走安全的参数化多行 INSERT 通道'
                    : '仅系统管理员可授信开启，运维人员默认走安全多行 INSERT 通道'
                }}
              </div>
            </div>
            <NSwitch v-model:value="model.trustedForLocalInfile" size="small" :disabled="!isAdmin" />
          </div>
          <NAlert v-if="model.trustedForLocalInfile" type="warning" show-icon class="mysql-infile__warn">
            安全警示：恶意 MySQL 服务端可借 0xFB LOCAL INFILE 读取宿主机文件。仅对可信内网自建实例开启；云 RDS 禁用时引擎会自动回退至多行 INSERT。
          </NAlert>
        </NCollapseItem>
      </template>
    </CommonDriverCollapse>
  </div>
</template>

<style scoped>
.engine-form-view { display: flex; flex-direction: column; gap: 14px; }
.mysql-infile__row { display: flex; align-items: center; justify-content: space-between; gap: 12px; }
.mysql-infile__label { font-size: 12px; color: var(--text-secondary); }
.mysql-infile__warn { margin-top: 10px; font-size: 12px; }
</style>
