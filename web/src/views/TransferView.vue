<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue';
import {
  NAlert, NButton, NCheckbox, NInput, NRadio, NRadioGroup, NSpace, NSwitch, NTabPane, NTabs, NTag, useMessage,
} from 'naive-ui';
import { Download, Eye, ShieldCheck, Upload } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse } from '@/api/client';
import type {
  TransferBundle, TransferConflictPolicy, TransferImportResultResponse,
  TransferPreviewResponse, TransferSecretMode, TransferSelection,
} from '@/api/types';
import { formatDateTime } from '@/composables/useFormatters';

/**
 * 管理员专属全局配置导入导出页（/transfer）：
 * - 导出：按模块多选（勾选作业强制锁定数据源）+ 脱敏 / 口令加密双模式 + 一键下载 JSON 备份包；
 * - 导入：上传 JSON → 本地解析展示各模块条数 → 多选要导入的模块（勾选作业强制锁定数据源且作业默认不启用）→ 预检 → 单事务原子导入。
 */
const message = useMessage();

const MODULE_LABELS: Record<string, string> = {
  Environments: '环境配置',
  Users: '用户账号',
  DataSources: '数据源',
  Jobs: '同步作业',
  JobGrants: '用户资产权限',
};

/* ===================== 导出状态 ===================== */
const exportSelection = reactive<Required<TransferSelection>>({
  includeEnvironments: true,
  includeDataSources: true,
  includeJobs: true,
  includeUsers: true,
  includeJobGrants: true,
});
const exportSecretMode = ref<TransferSecretMode>('Omit');
const exportPassphrase = ref('');
const exportPassphraseConfirm = ref('');
const exporting = ref(false);

// 作业与数据源强耦合：勾选同步作业时自动勾选并锁定数据源，同时默认推荐勾选环境配置
watch(
  () => exportSelection.includeJobs,
  (val) => {
    if (val) {
      exportSelection.includeDataSources = true;
      exportSelection.includeEnvironments = true;
    }
  },
  { immediate: true },
);

async function handleExport() {
  if (
    !exportSelection.includeEnvironments &&
    !exportSelection.includeUsers &&
    !exportSelection.includeDataSources &&
    !exportSelection.includeJobs &&
    !exportSelection.includeJobGrants
  ) {
    return message.warning('请至少勾选一个要导出的模块');
  }

  if (exportSecretMode.value === 'PassphraseEncrypted') {
    if (exportPassphrase.value.length < 8) {
      return message.warning('导出保护口令长度不能少于 8 位');
    }
    if (exportPassphrase.value !== exportPassphraseConfirm.value) {
      return message.warning('两次输入的导出保护口令不一致');
    }
  }

  exporting.value = true;
  try {
    const bundle = unwrapApiResponse(
      await apiClient.POST('/api/transfer/export', {
        body: {
          selection: { ...exportSelection },
          secretMode: exportSecretMode.value,
          passphrase: exportSecretMode.value === 'PassphraseEncrypted' ? exportPassphrase.value : null,
        },
      }),
    );

    const json = JSON.stringify(bundle, null, 2);
    const blob = new Blob([json], { type: 'application/json;charset=utf-8' });
    const url = URL.createObjectURL(blob);
    const now = new Date();
    const stamp = `${now.getFullYear()}${String(now.getMonth() + 1).padStart(2, '0')}${String(now.getDate()).padStart(2, '0')}-${String(now.getHours()).padStart(2, '0')}${String(now.getMinutes()).padStart(2, '0')}${String(now.getSeconds()).padStart(2, '0')}`;
    const a = document.createElement('a');
    a.href = url;
    a.download = `etlkit-backup-${stamp}.json`;
    a.click();
    URL.revokeObjectURL(url);
    message.success('全局配置备份包已导出');
  } catch (err) {
    message.error(extractErrorMessage(err, '导出配置失败'));
  } finally {
    exporting.value = false;
  }
}

/* ===================== 导入状态 ===================== */
const fileInputRef = ref<HTMLInputElement | null>(null);
const loadedFileName = ref('');
const loadedBundle = ref<TransferBundle | null>(null);
const importSelection = reactive<Required<TransferSelection>>({
  includeEnvironments: false,
  includeDataSources: false,
  includeJobs: false,
  includeUsers: false,
  includeJobGrants: false,
});
const conflictPolicy = ref<TransferConflictPolicy>('SkipExisting');
const importPassphrase = ref('');
const preserveWatermarks = ref(false);
const resetImportedUserPasswords = ref(false);
const previewing = ref(false);
const importing = ref(false);
const previewResult = ref<TransferPreviewResponse | null>(null);
const importResult = ref<TransferImportResultResponse | null>(null);

const bundleIsWholeEncrypted = computed(() => Boolean(loadedBundle.value?.encryptedPayload));
const hasKnownBundleCounts = computed(
  () => !bundleIsWholeEncrypted.value || Boolean(loadedBundle.value?.payloadCounts),
);

const bundleCounts = computed(() => {
  const counts = loadedBundle.value?.payloadCounts;
  if (bundleIsWholeEncrypted.value && counts) {
    return {
      environments: counts.environments ?? 0,
      users: counts.users ?? 0,
      dataSources: counts.dataSources ?? 0,
      jobs: counts.jobs ?? 0,
      jobGrants: counts.jobGrants ?? 0,
    };
  }
  return {
    environments: loadedBundle.value?.environments?.length ?? 0,
    users: loadedBundle.value?.users?.length ?? 0,
    dataSources: loadedBundle.value?.dataSources?.length ?? 0,
    jobs: loadedBundle.value?.jobs?.length ?? 0,
    jobGrants: loadedBundle.value?.jobGrants?.length ?? 0,
  };
});

const bundleNeedsPassphrase = computed(
  () =>
    bundleIsWholeEncrypted.value ||
    (loadedBundle.value?.secretMode === 'PassphraseEncrypted' &&
      importSelection.includeDataSources &&
      (loadedBundle.value.dataSources ?? []).some((d) => Boolean(d.protectedPasswordEnvelope))),
);

// 强耦合联动：勾选导入作业时强制勾选并锁定数据源
watch(
  () => importSelection.includeJobs,
  (val) => {
    if (val) {
      importSelection.includeDataSources = true;
    }
    previewResult.value = null;
  },
);

watch(
  [
    () => importSelection.includeEnvironments,
    () => importSelection.includeDataSources,
    () => importSelection.includeUsers,
    () => importSelection.includeJobGrants,
    conflictPolicy,
    importPassphrase,
  ],
  () => {
    previewResult.value = null;
  },
);

function triggerFilePick() {
  fileInputRef.value?.click();
}

async function handleFileSelected(event: Event) {
  const input = event.target as HTMLInputElement;
  const file = input.files?.[0];
  if (!file) return;
  try {
    const text = await file.text();
    const parsed = JSON.parse(text) as TransferBundle;
    loadedFileName.value = file.name;
    loadedBundle.value = parsed;
    previewResult.value = null;
    importResult.value = null;
    importPassphrase.value = '';

    // 按导出包内实际存在数据的模块默认勾选（v2 整包加密优先按外层 payloadCounts 自动勾选；缺失摘要时默认放开全部）
    importSelection.includeEnvironments = !hasKnownBundleCounts.value || bundleCounts.value.environments > 0;
    importSelection.includeDataSources = !hasKnownBundleCounts.value || bundleCounts.value.dataSources > 0;
    importSelection.includeJobs = !hasKnownBundleCounts.value || bundleCounts.value.jobs > 0;
    importSelection.includeUsers = !hasKnownBundleCounts.value || bundleCounts.value.users > 0;
    importSelection.includeJobGrants = !hasKnownBundleCounts.value || bundleCounts.value.jobGrants > 0;
    if (importSelection.includeJobs) {
      importSelection.includeDataSources = true;
    }
    message.success(`已解析备份文件「${file.name}」，请确认勾选要导入的模块并点击预检`);
  } catch {
    message.error('无法解析 JSON 文件，请确认选择的是有效的 EtlKit 导出备份包');
  } finally {
    input.value = '';
  }
}

function buildImportBody() {
  return {
    bundle: loadedBundle.value!,
    selection: { ...importSelection },
    conflictPolicy: conflictPolicy.value,
    passphrase: importPassphrase.value || null,
    preserveWatermarks: preserveWatermarks.value,
    resetImportedUserPasswords: resetImportedUserPasswords.value,
  };
}

async function handlePreviewImport() {
  if (!loadedBundle.value) return message.warning('请先选择导出的 JSON 备份文件');
  previewing.value = true;
  importResult.value = null;
  try {
    previewResult.value = unwrapApiResponse(
      await apiClient.POST('/api/transfer/preview', { body: buildImportBody() }),
    );
  } catch (err) {
    message.error(extractErrorMessage(err, '预检导入包失败'));
  } finally {
    previewing.value = false;
  }
}

async function handleExecuteImport() {
  if (!loadedBundle.value) return;
  importing.value = true;
  try {
    const res = unwrapApiResponse(
      await apiClient.POST('/api/transfer/import', { body: buildImportBody() }),
    );
    importResult.value = res;
    previewResult.value = null;
    message.success('全局配置导入成功！所有导入的同步作业已默认置为未启用状态。');
  } catch (err) {
    message.error(extractErrorMessage(err, '执行导入失败'));
  } finally {
    importing.value = false;
  }
}
</script>

<template>
  <div class="page-container">
    <div class="surface-card transfer-card">
      <NTabs type="line" animated>
        <!-- ==================== 导出 Tab ==================== -->
        <NTabPane name="export" tab="导出配置包">
          <div class="transfer-section">
            <NAlert type="info" :bordered="false">
              导出内容严格遵循安全护栏：永不包含登录会话（AuthSessions）；无密码导出不含数据源密码；若需无损迁移并防止备份文件泄漏敏感配置或用户哈希，请选择「口令整包加密导出」。
            </NAlert>

            <div class="block">
              <div class="block__title">1. 选择要导出的数据模块</div>
              <div class="checkbox-grid">
                <NCheckbox v-model:checked="exportSelection.includeEnvironments">
                  环境配置（含 ${VAR} 变量）
                </NCheckbox>
                <NCheckbox
                  v-model:checked="exportSelection.includeDataSources"
                  :disabled="exportSelection.includeJobs"
                >
                  数据源配置
                  <span v-if="exportSelection.includeJobs" class="muted-text">（作业强依赖，已自动锁定）</span>
                </NCheckbox>
                <NCheckbox v-model:checked="exportSelection.includeJobs">
                  同步作业与子任务
                </NCheckbox>
                <NCheckbox v-model:checked="exportSelection.includeUsers">
                  用户账号（口令模式下随整包二次加密）
                </NCheckbox>
                <NCheckbox v-model:checked="exportSelection.includeJobGrants">
                  用户资产权限（作业共享授权）
                </NCheckbox>
              </div>
            </div>

            <div class="block">
              <div class="block__title">2. 导出加密保护策略</div>
              <NRadioGroup v-model:value="exportSecretMode">
                <NSpace vertical :size="8">
                  <NRadio value="Omit">
                    无密码脱敏导出（默认，明文 JSON，不导出数据源密码；跨机导入后手动补填）
                  </NRadio>
                  <NRadio value="PassphraseEncrypted">
                    口令整包加密导出（使用导出密码经 PBKDF2-SHA256 + AES-256-GCM 对整个导出数据二次加密，外层不暴露明文与用户哈希）
                  </NRadio>
                </NSpace>
              </NRadioGroup>

              <div v-if="exportSecretMode === 'PassphraseEncrypted'" class="passphrase-grid">
                <div class="field">
                  <label>导出保护口令 *（至少 8 位）</label>
                  <NInput
                    v-model:value="exportPassphrase"
                    type="password"
                    show-password-on="click"
                    size="small"
                    placeholder="请设置用于整包加密导出数据的保护口令"
                  />
                </div>
                <div class="field">
                  <label>确认保护口令 *</label>
                  <NInput
                    v-model:value="exportPassphraseConfirm"
                    type="password"
                    show-password-on="click"
                    size="small"
                    placeholder="请再次输入保护口令"
                  />
                </div>
              </div>
            </div>

            <div class="actions-bar">
              <NButton type="primary" :loading="exporting" @click="handleExport">
                <template #icon><Download :size="14" /></template>
                导出全局配置 JSON 备份包
              </NButton>
            </div>
          </div>
        </NTabPane>

        <!-- ==================== 导入 Tab ==================== -->
        <NTabPane name="import" tab="导入配置包">
          <div class="transfer-section">
            <div class="block">
              <div class="block__title">1. 上传备份 JSON 文件</div>
              <input
                ref="fileInputRef"
                type="file"
                accept=".json,application/json"
                style="display: none"
                @change="handleFileSelected"
              />
              <NSpace align="center" :size="12">
                <NButton secondary type="primary" @click="triggerFilePick">
                  <template #icon><Upload :size="14" /></template>
                  选择 JSON 备份文件
                </NButton>
                <span v-if="loadedFileName" class="mono">{{ loadedFileName }}</span>
                <span v-else class="muted-text">支持历史版本导出包（向后兼容，缺省字段自动补默认值）</span>
              </NSpace>

              <div v-if="loadedBundle" class="bundle-meta">
                <NTag size="small" type="info" :bordered="false" class="mono">
                  格式版本 v{{ loadedBundle.formatVersion ?? 1 }}
                </NTag>
                <NTag size="small" :bordered="false">
                  导出时间：{{ formatDateTime(loadedBundle.exportedAtUtc) }}
                </NTag>
                <NTag
                  size="small"
                  :type="bundleIsWholeEncrypted || loadedBundle.secretMode === 'PassphraseEncrypted' ? 'warning' : 'default'"
                  :bordered="false"
                >
                  加密模式：{{
                    bundleIsWholeEncrypted
                      ? '口令整包二次加密（需输入口令解密）'
                      : loadedBundle.secretMode === 'PassphraseEncrypted'
                        ? '旧版口令加密（需输入口令解密）'
                        : '无密码脱敏（不含数据源密码）'
                  }}
                </NTag>
              </div>
            </div>

            <template v-if="loadedBundle">
              <div class="block">
                <div class="block__title">2. 勾选需要导入的数据模块</div>
                <div class="checkbox-grid">
                  <NCheckbox
                    v-model:checked="importSelection.includeEnvironments"
                    :disabled="hasKnownBundleCounts && bundleCounts.environments === 0"
                  >
                    环境配置（{{ hasKnownBundleCounts ? `${bundleCounts.environments} 条` : '待解密查看' }}）
                  </NCheckbox>
                  <NCheckbox
                    v-model:checked="importSelection.includeDataSources"
                    :disabled="(hasKnownBundleCounts && bundleCounts.dataSources === 0) || importSelection.includeJobs"
                  >
                    数据源（{{ hasKnownBundleCounts ? `${bundleCounts.dataSources} 条` : '待解密查看' }}）
                    <span v-if="importSelection.includeJobs" class="muted-text">（勾选作业时必选）</span>
                  </NCheckbox>
                  <NCheckbox
                    v-model:checked="importSelection.includeJobs"
                    :disabled="hasKnownBundleCounts && bundleCounts.jobs === 0"
                  >
                    同步作业（{{ hasKnownBundleCounts ? `${bundleCounts.jobs} 条，` : '' }}导入后默认不启用）
                  </NCheckbox>
                  <NCheckbox
                    v-model:checked="importSelection.includeUsers"
                    :disabled="hasKnownBundleCounts && bundleCounts.users === 0"
                  >
                    用户账号（{{ hasKnownBundleCounts ? `${bundleCounts.users} 条` : '待解密查看' }}）
                  </NCheckbox>
                  <NCheckbox
                    v-model:checked="importSelection.includeJobGrants"
                    :disabled="hasKnownBundleCounts && bundleCounts.jobGrants === 0"
                  >
                    用户资产权限（{{ hasKnownBundleCounts ? `${bundleCounts.jobGrants} 条` : '待解密查看' }}）
                  </NCheckbox>
                </div>

                <NAlert v-if="importSelection.includeJobs" type="warning" :bordered="false" style="margin-top: 10px">
                  安全提示：作业与数据源紧密耦合，已强制联动导入数据源；所有导入的同步作业将统一置为「未启用」，请在核对目标库后手动启用。
                </NAlert>
              </div>

              <div class="block">
                <div class="block__title">3. 冲突策略与解密口令</div>
                <NSpace vertical :size="10">
                  <NRadioGroup v-model:value="conflictPolicy">
                    <NSpace :size="16">
                      <NRadio value="SkipExisting">跳过已存在记录（默认安全）</NRadio>
                      <NRadio value="OverwriteExisting">覆盖更新已存在记录</NRadio>
                    </NSpace>
                  </NRadioGroup>

                  <NSpace :size="20">
                    <label class="switch-row">
                      <NSwitch v-model:value="preserveWatermarks" size="small" />
                      <span>保留原增量水位线（默认清空）</span>
                    </label>
                    <label class="switch-row">
                      <NSwitch v-model:value="resetImportedUserPasswords" size="small" />
                      <span>为新导入用户重置随机初始密码</span>
                    </label>
                  </NSpace>

                  <div v-if="bundleNeedsPassphrase" class="field" style="max-width: 380px">
                    <label>
                      导出保护口令 *（{{ bundleIsWholeEncrypted ? '用于解密整包导出数据' : '用于解密数据源密码' }}）
                    </label>
                    <NInput
                      v-model:value="importPassphrase"
                      type="password"
                      show-password-on="click"
                      size="small"
                      placeholder="请输入导出该备份包时设置的保护口令"
                    />
                  </div>
                </NSpace>
              </div>

              <div class="actions-bar">
                <NButton secondary type="primary" :loading="previewing" @click="handlePreviewImport">
                  <template #icon><Eye :size="14" /></template>
                  预检导入内容
                </NButton>
                <NButton
                  type="primary"
                  :loading="importing"
                  :disabled="!previewResult?.canImport"
                  @click="handleExecuteImport"
                >
                  <template #icon><ShieldCheck :size="14" /></template>
                  确认执行导入
                </NButton>
              </div>

              <!-- 预检报告 -->
              <div v-if="previewResult" class="block">
                <div class="block__title">预检报告</div>
                <NAlert v-for="(err, i) in previewResult.errors" :key="`err-${i}`" type="error" :bordered="false" style="margin-bottom: 6px">
                  {{ err }}
                </NAlert>
                <NAlert v-for="(w, i) in previewResult.warnings" :key="`warn-${i}`" type="warning" :bordered="false" style="margin-bottom: 6px">
                  {{ w }}
                </NAlert>

                <table class="stats-table">
                  <thead>
                    <tr>
                      <th>模块</th>
                      <th>是否导入</th>
                      <th>包内总数</th>
                      <th>预计新建</th>
                      <th>预计覆盖</th>
                      <th>预计跳过</th>
                    </tr>
                  </thead>
                  <tbody>
                    <tr v-for="m in previewResult.modules" :key="m.module">
                      <td>{{ MODULE_LABELS[m.module ?? ''] ?? m.module }}</td>
                      <td>{{ m.selected ? '是' : '否' }}</td>
                      <td class="mono tabular-nums">{{ m.totalInBundle }}</td>
                      <td class="mono tabular-nums">{{ m.toCreate }}</td>
                      <td class="mono tabular-nums">{{ m.toOverwrite }}</td>
                      <td class="mono tabular-nums">{{ m.toSkip }}</td>
                    </tr>
                  </tbody>
                </table>
              </div>

              <!-- 导入结果汇总 -->
              <div v-if="importResult" class="block">
                <div class="block__title">导入完成汇总</div>
                <NAlert type="success" :bordered="false" style="margin-bottom: 8px">
                  单事务原子导入已完成。所有导入的同步作业均处于「未启用」状态。
                </NAlert>
                <NAlert
                  v-if="(importResult.dataSourcesNeedingPassword?.length ?? 0) > 0"
                  type="warning"
                  :bordered="false"
                  style="margin-bottom: 8px"
                >
                  以下新建数据源未包含密码，请前往「数据源」页面补填密码：
                  <strong>{{ importResult.dataSourcesNeedingPassword?.join('、') }}</strong>
                </NAlert>
                <NAlert v-for="(w, i) in importResult.warnings" :key="`rw-${i}`" type="info" :bordered="false" style="margin-bottom: 6px">
                  {{ w }}
                </NAlert>

                <table class="stats-table">
                  <thead>
                    <tr>
                      <th>模块</th>
                      <th>包内总数</th>
                      <th>已新建</th>
                      <th>已覆盖</th>
                      <th>已跳过</th>
                    </tr>
                  </thead>
                  <tbody>
                    <tr v-for="m in importResult.modules" :key="m.module">
                      <td>{{ MODULE_LABELS[m.module ?? ''] ?? m.module }}</td>
                      <td class="mono tabular-nums">{{ m.totalInBundle }}</td>
                      <td class="mono tabular-nums">{{ m.toCreate }}</td>
                      <td class="mono tabular-nums">{{ m.toOverwrite }}</td>
                      <td class="mono tabular-nums">{{ m.toSkip }}</td>
                    </tr>
                  </tbody>
                </table>

                <div v-if="(importResult.generatedUserPasswords?.length ?? 0) > 0" style="margin-top: 10px">
                  <div class="block__title">新导入用户临时初始密码（仅展示一次，请妥善保存）</div>
                  <table class="stats-table">
                    <thead>
                      <tr>
                        <th>用户名</th>
                        <th>一次性初始密码</th>
                      </tr>
                    </thead>
                    <tbody>
                      <tr v-for="u in importResult.generatedUserPasswords" :key="u.username">
                        <td class="mono">{{ u.username }}</td>
                        <td class="mono">{{ u.initialPassword }}</td>
                      </tr>
                    </tbody>
                  </table>
                </div>
              </div>
            </template>
          </div>
        </NTabPane>
      </NTabs>
    </div>
  </div>
</template>

<style scoped>
.transfer-card { padding: 14px 18px; }
.transfer-section { display: flex; flex-direction: column; gap: 14px; padding-top: 6px; }
.block {
  padding: 12px 14px;
  border: 1px solid var(--border-color);
  border-radius: var(--radius-md);
  background: var(--bg-surface-muted);
}
.block__title { font-size: 13px; font-weight: 600; color: var(--text-primary); margin-bottom: 10px; }
.checkbox-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 10px; }
.passphrase-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 10px; margin-top: 10px; }
.field { display: flex; flex-direction: column; gap: 4px; }
.field label { font-size: 12px; color: var(--text-secondary); }
.switch-row { display: inline-flex; align-items: center; gap: 6px; font-size: 12px; color: var(--text-secondary); cursor: pointer; }
.bundle-meta { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; margin-top: 10px; }
.actions-bar { display: flex; align-items: center; gap: 10px; }
.stats-table { width: 100%; border-collapse: collapse; font-size: 12px; background: var(--bg-surface); border: 1px solid var(--border-color); }
.stats-table th, .stats-table td { padding: 7px 10px; border-bottom: 1px solid var(--border-color); text-align: left; }
.stats-table th { background: var(--bg-table-header); color: var(--text-secondary); font-weight: 600; }
</style>
