<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import {
  NAlert, NCollapse, NCollapseItem, NInput, NInputNumber, NSelect, NSwitch,
} from 'naive-ui';
import KeyValueTable from '@/components/common/KeyValueTable.vue';
import VarInsertInput from '@/components/common/VarInsertInput.vue';
import type { HttpApiAuthInjectLocation, HttpApiAuthMode } from '@/api/types';
import type { HttpApiFormModel } from '../engineFormModel';

/**
 * HTTP/REST API 专属数据源参数视图（绑定独立的 HttpApiFormModel 实例）：
 * 集中配置 Base URL、同步前认证接口（支持令牌与扩展字段提取及 TTL 缓存）、默认认证头填充、默认自定义 Header 与默认查询参数。
 */
const props = defineProps<{
  model: HttpApiFormModel;
  isEditMode: boolean;
  editingHasPassword: boolean;
  existingDataSourceId?: string | null;
}>();

const emit = defineEmits<{ 'validation-change': [hasErrors: boolean] }>();

const defaultHeadersErr = ref(false);
const defaultQueryErr = ref(false);
const authHeadersErr = ref(false);
const extractFieldsErr = ref(false);

const hasAnyErrors = computed(
  () => defaultHeadersErr.value || defaultQueryErr.value || authHeadersErr.value || extractFieldsErr.value,
);
watch(hasAnyErrors, (v) => emit('validation-change', v), { immediate: true });

const authModeOptions: Array<{ label: string; value: HttpApiAuthMode }> = [
  { label: '无认证 (None)', value: 'None' },
  { label: '同步前认证接口 (PreSyncEndpoint)', value: 'PreSyncEndpoint' },
  { label: '静态 Bearer Token', value: 'BearerToken' },
  { label: '静态 API Key', value: 'ApiKey' },
  { label: 'HTTP Basic 认证', value: 'Basic' },
];

const httpMethodOptions = [
  { label: 'POST', value: 'POST' },
  { label: 'GET', value: 'GET' },
];

const contentTypeOptions = [
  { label: 'application/json', value: 'application/json' },
  { label: 'application/x-www-form-urlencoded', value: 'application/x-www-form-urlencoded' },
];

const injectLocationOptions: Array<{ label: string; value: HttpApiAuthInjectLocation }> = [
  { label: 'HTTP 请求头 (Header)', value: 'Header' },
  { label: 'URL 查询参数 (Query)', value: 'Query' },
];

const showCredentials = computed(() => props.model.httpApi.preSyncAuth.mode !== 'None');
const showInjectSettings = computed(() =>
  props.model.httpApi.preSyncAuth.mode === 'PreSyncEndpoint' ||
  props.model.httpApi.preSyncAuth.mode === 'BearerToken' ||
  props.model.httpApi.preSyncAuth.mode === 'ApiKey',
);
const isPreSync = computed(() => props.model.httpApi.preSyncAuth.mode === 'PreSyncEndpoint');

const passwordLabel = computed(() => {
  switch (props.model.httpApi.preSyncAuth.mode) {
    case 'BearerToken':
      return '静态 Bearer Token（加密存储）';
    case 'ApiKey':
      return '静态 API Key（加密存储）';
    case 'PreSyncEndpoint':
      return '认证密钥 / Password（模板中通过 ${PASSWORD} 引用）';
    default:
      return '密码 / Secret（加密存储）';
  }
});

const validateHeaderKey = (val: string) =>
  /[\r\n\0:]/.test(val) ? '请求头名称禁止包含冒号或换行控制字符' : null;
const validateNoCtrl = (val: string) =>
  /[\r\n\0]/.test(val) ? '禁止包含换行或控制字符' : null;

function handleBaseUrlUpdate(val: string) {
  props.model.httpApi.baseUrl = val;
  props.model.host = val;
}
</script>

<template>
  <div class="httpapi-form">
    <NAlert type="info" :bordered="false" class="httpapi-form__tip">
      HTTP/REST API 数据源仅作为同步源端，支持同步前认证、默认认证头自动填充、自定义 Header 及 URL 函数占位符；密钥统一经 DataProtection 加密入库。
    </NAlert>

    <section class="api-block">
      <div class="api-block__heading">基础连接地址</div>
      <div class="api-block__grid-2">
        <div class="api-block__field api-block__span-2">
          <span class="api-block__label">基础 URL (Base URL) *</span>
          <VarInsertInput
            :model-value="model.httpApi.baseUrl || model.host"
            placeholder="例如：https://api.example.com/v1 或 ${API_BASE_URL}"
            @update:model-value="handleBaseUrlUpdate"
          />
        </div>
        <div class="api-block__field">
          <span class="api-block__label">单次请求超时 (秒)</span>
          <NInputNumber
            :value="model.httpApi.requestTimeoutSeconds"
            :min="1"
            :max="3600"
            size="small"
            :show-button="false"
            @update:value="(v) => (model.httpApi.requestTimeoutSeconds = v ?? 60)"
          />
        </div>
        <div class="api-block__field api-block__switch">
          <span class="api-block__label">允许跟随 3xx 重定向（默认关闭防 SSRF）</span>
          <NSwitch v-model:value="model.httpApi.followRedirects" size="small" />
        </div>
      </div>
    </section>

    <section class="api-block">
      <div class="api-block__heading">同步前认证与默认认证头</div>
      <div class="api-block__grid-2">
        <div class="api-block__field api-block__span-2">
          <span class="api-block__label">认证方式</span>
          <NSelect
            v-model:value="model.httpApi.preSyncAuth.mode"
            :options="authModeOptions"
            size="small"
          />
        </div>

        <template v-if="showCredentials">
          <div class="api-block__field">
            <span class="api-block__label">账号 / AppId（模板通过 ${USERNAME} 引用）</span>
            <VarInsertInput
              v-model="model.username"
              placeholder="可选，支持 ${VAR}"
            />
          </div>
          <div class="api-block__field">
            <span class="api-block__label">{{ passwordLabel }}</span>
            <NInput
              v-model:value="model.password"
              type="password"
              show-password-on="click"
              size="small"
              :placeholder="isEditMode && editingHasPassword ? '已加密保存，留空则保持不变' : '请输入密钥或密码'"
            />
          </div>
        </template>

        <template v-if="isPreSync">
          <div class="api-block__field api-block__span-2">
            <span class="api-block__label">认证接口 URL（支持相对路径、${VAR} 与函数占位）*</span>
            <VarInsertInput
              v-model="model.httpApi.preSyncAuth.authUrl"
              placeholder="例如：/oauth/token 或 https://auth.example.com/login"
            />
          </div>
          <div class="api-block__field">
            <span class="api-block__label">认证请求方法</span>
            <NSelect
              v-model:value="model.httpApi.preSyncAuth.httpMethod"
              :options="httpMethodOptions"
              size="small"
            />
          </div>
          <div class="api-block__field">
            <span class="api-block__label">认证内容类型</span>
            <NSelect
              v-model:value="model.httpApi.preSyncAuth.contentType"
              :options="contentTypeOptions"
              size="small"
            />
          </div>
          <div class="api-block__field api-block__span-2">
            <span class="api-block__label">认证请求体模板（支持 ${USERNAME}、${PASSWORD}、${DateNow()}）</span>
            <NInput
              v-model:value="model.httpApi.preSyncAuth.bodyTemplate"
              type="textarea"
              :autosize="{ minRows: 2, maxRows: 5 }"
              size="small"
              placeholder='例如：{"appId":"${USERNAME}","secret":"${PASSWORD}","timestamp":"${Timestamp()}"}'
            />
          </div>
          <div class="api-block__field">
            <span class="api-block__label">主令牌提取路径（注入为 ${auth.token}）</span>
            <NInput
              v-model:value="model.httpApi.preSyncAuth.tokenJsonPath"
              size="small"
              placeholder="例如：data.access_token 或 $header:X-Auth-Token"
            />
          </div>
          <div class="api-block__field">
            <span class="api-block__label">有效期(秒)路径 / 默认缓存秒数</span>
            <div class="api-block__inline">
              <NInput
                v-model:value="model.httpApi.preSyncAuth.expiresInJsonPath"
                size="small"
                placeholder="如 data.expires_in"
              />
              <NInputNumber
                :value="model.httpApi.preSyncAuth.defaultCacheSeconds"
                :min="0"
                :max="86400"
                size="small"
                :show-button="false"
                placeholder="TTL(s)"
                style="width: 96px"
                @update:value="(v) => (model.httpApi.preSyncAuth.defaultCacheSeconds = v ?? 0)"
              />
            </div>
          </div>
        </template>

        <template v-if="showInjectSettings">
          <div class="api-block__field">
            <span class="api-block__label">令牌自动注入位置</span>
            <NSelect
              v-model:value="model.httpApi.preSyncAuth.injectLocation"
              :options="injectLocationOptions"
              size="small"
            />
          </div>
          <div class="api-block__field">
            <span class="api-block__label">认证头 / 参数名称</span>
            <NInput
              v-model:value="model.httpApi.preSyncAuth.injectName"
              size="small"
              placeholder="默认 Authorization 或 X-API-Key"
            />
          </div>
          <div class="api-block__field api-block__span-2">
            <span class="api-block__label">默认认证值模板</span>
            <NInput
              v-model:value="model.httpApi.preSyncAuth.injectValueTemplate"
              size="small"
              placeholder="默认 Bearer ${auth.token}"
            />
          </div>
        </template>
      </div>
    </section>

    <NCollapse>
      <NCollapseItem name="defaultHeaders" title="默认自定义请求头 (Default Headers)">
        <KeyValueTable
          :model-value="model.httpApi.defaultHeaders"
          key-placeholder="Header 名，如 X-Tenant-Id"
          value-placeholder="值，支持 ${VAR} / ${auth.tenant} / DateNow()"
          add-button-text="添加默认 Header"
          empty-text="暂无默认自定义请求头"
          :validate-key="validateHeaderKey"
          :validate-value="validateNoCtrl"
          @update:model-value="(val) => (model.httpApi.defaultHeaders = val)"
          @validation-change="(v) => (defaultHeadersErr = v)"
        />
      </NCollapseItem>

      <NCollapseItem name="defaultQuery" title="默认 URL 查询参数 (Default Query Parameters)">
        <KeyValueTable
          :model-value="model.httpApi.defaultQueryParameters"
          key-placeholder="参数名，如 format"
          value-placeholder="值，支持文本或 DateUTCNow()"
          add-button-text="添加默认查询参数"
          empty-text="暂无默认查询参数"
          :validate-value="validateNoCtrl"
          @update:model-value="(val) => (model.httpApi.defaultQueryParameters = val)"
          @validation-change="(v) => (defaultQueryErr = v)"
        />
      </NCollapseItem>

      <NCollapseItem v-if="isPreSync" name="authExtra" title="同步前认证扩展请求头与提取字段">
        <div class="api-block__sub">
          <div class="api-block__label">认证请求自定义 Header</div>
          <KeyValueTable
            :model-value="model.httpApi.preSyncAuth.headers"
            key-placeholder="Header 名"
            value-placeholder="值，支持 ${VAR}"
            add-button-text="添加认证 Header"
            empty-text="暂无认证请求头"
            :validate-key="validateHeaderKey"
            :validate-value="validateNoCtrl"
            @update:model-value="(val) => (model.httpApi.preSyncAuth.headers = val)"
            @validation-change="(v) => (authHeadersErr = v)"
          />
        </div>
        <div class="api-block__sub">
          <div class="api-block__label">额外响应提取字段（注入为 ${auth.&lt;字段名&gt;}）</div>
          <KeyValueTable
            :model-value="model.httpApi.preSyncAuth.extractFields"
            key-placeholder="变量名，如 tenantId"
            value-placeholder="JSON 路径或 $header:Set-Cookie"
            add-button-text="添加提取字段"
            empty-text="暂无额外提取字段"
            :validate-value="validateNoCtrl"
            @update:model-value="(val) => (model.httpApi.preSyncAuth.extractFields = val)"
            @validation-change="(v) => (extractFieldsErr = v)"
          />
        </div>
      </NCollapseItem>
    </NCollapse>
  </div>
</template>

<style scoped>
.httpapi-form { display: flex; flex-direction: column; gap: 12px; }
.httpapi-form__tip { font-size: 12px; }
.api-block {
  padding: 12px;
  border: 1px solid var(--border-color);
  border-radius: var(--radius-md);
  background-color: var(--bg-surface-muted);
}
.api-block__heading { font-size: 12px; font-weight: 600; color: var(--text-primary); margin-bottom: 10px; }
.api-block__grid-2 { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 10px; }
.api-block__span-2 { grid-column: span 2; }
.api-block__field { display: flex; flex-direction: column; gap: 4px; }
.api-block__switch { justify-content: space-between; align-items: flex-start; padding-bottom: 4px; }
.api-block__label { font-size: 12px; color: var(--text-secondary); }
.api-block__inline { display: flex; gap: 6px; align-items: center; }
.api-block__sub { display: flex; flex-direction: column; gap: 6px; margin-bottom: 10px; }
</style>
