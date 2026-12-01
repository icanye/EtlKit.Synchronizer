<script setup lang="ts">
import { computed, onUnmounted, reactive, ref, watch } from 'vue';
import {
  NAlert, NButton, NCollapse, NCollapseItem, NDrawer, NDrawerContent,
  NInput, NInputNumber, NRadioButton, NRadioGroup, NSelect, NSpace, NSwitch, NTag,
  type SelectGroupOption, type SelectOption, useMessage,
} from 'naive-ui';
import { FileCode2, Play, RefreshCw } from 'lucide-vue-next';
import { apiClient, extractErrorMessage, unwrapApiResponse } from '@/api/client';
import type {
  ColumnMapping, DataSourceResponse, DbEngine, HttpApiSourceConfig, SchemaPlanRequest, SyncMode, SyncSourceKind,
  TableSchemaResponse, TableSummary, UpsertSyncTableTaskRequest,
} from '@/api/types';
import {
  BATCH_SIZE_PRESETS, DEFAULT_BATCH_SIZE, DEFAULT_MAX_BATCH_BYTES,
  HIGH_PRECISION_NUMERIC_POLICY_OPTIONS, MAX_CUSTOM_QUERY_SQL_LENGTH,
  ORACLE_EMPTY_STRING_POLICY_OPTIONS, SCHEMA_SYNC_POLICY_OPTIONS,
  SYNC_MODE_OPTIONS, SYNC_SOURCE_KIND_OPTIONS,
  validateCustomQuerySql, validateFilterSql,
} from '@/constants/syncPolicies';
import { ENGINE_META } from '@/constants/engines';
import { useAuthStore } from '@/stores/auth';
import { useDataSourceStore } from '@/stores/datasources';
import ColumnMappingTable from './ColumnMappingTable.vue';
import HttpApiTaskConfigPanel from './HttpApiTaskConfigPanel.vue';

export interface TaskDataSourceSnapshot {
  sourceDataSourceName?: string | null;
  sourceEngine?: DbEngine | null;
  targetDataSourceName?: string | null;
  targetEngine?: DbEngine | null;
}

/**
 * 单表任务与列映射配置抽屉（Screen 4，680px 全视口遮罩）：
 * - 编辑态：承担源/目表级联探查、公共/我的分组筛选、目标库过滤公共只读源、无主键防呆、过滤 SQL 预检及列映射编辑；
 * - 只读态（Viewer / ReadOnly / Operate）：纯配置快照展示，不触发实时连库 /tables 与 /schema 请求，隐藏 DDL 预览。
 */
const props = defineProps<{
  show: boolean;
  task: UpsertSyncTableTaskRequest | null;
  snapshot?: TaskDataSourceSnapshot | null;
  environmentKey?: string;
  defaultBatchSize?: number;
  /** 只读模式（禁止修改配置且不触发实时数据源元数据探查） */
  readonly?: boolean;
  /** 是否允许预览目标表 DDL（默认仅非只读模式可见） */
  showPreviewDdl?: boolean;
}>();

const emit = defineEmits<{
  'update:show': [value: boolean];
  save: [task: UpsertSyncTableTaskRequest];
  'preview-ddl': [request: SchemaPlanRequest];
  'after-leave': [];
}>();

const message = useMessage();
const authStore = useAuthStore();
const dsStore = useDataSourceStore();

// Naive UI NSelect 要求可变数组选项，避免 readonly 常量数组触发 TS4104
const schemaPolicyOptions = [...SCHEMA_SYNC_POLICY_OPTIONS];
const oraclePolicyOptions = [...ORACLE_EMPTY_STRING_POLICY_OPTIONS];
const highPrecisionOptions = [...HIGH_PRECISION_NUMERIC_POLICY_OPTIONS];

const draft = reactive<UpsertSyncTableTaskRequest>({});
const sourceTables = ref<TableSummary[]>([]);
const targetTables = ref<TableSummary[]>([]);
const sourceSchemaInfo = ref<TableSchemaResponse | null>(null);
const targetSchemaInfo = ref<TableSchemaResponse | null>(null);
const loadingSourceTables = ref(false);
const loadingSourceSchema = ref(false);
const parsingQuerySchema = ref(false);
const lastParsedQuerySql = ref<string | null>(null);
const loadingSource = computed(() => loadingSourceTables.value || loadingSourceSchema.value);
const loadingTarget = ref(false);
const customBatchMode = ref(false);
const expandedAdvanced = ref<string[]>([]);

/**
 * 源/目标表列表、表 Schema 与自定义 SQL 列探查的独立递增请求序号与卸载守卫（BUG-FE-04）：
 * 快速连续切换源/目标库、源端类型、表名或重解析 SQL 时，丢弃先发后到的慢响应，杜绝过期列表与旧列映射脏写。
 */
let sourceTablesSeq = 0;
let targetTablesSeq = 0;
let sourceSchemaSeq = 0;
let targetSchemaSeq = 0;
let querySchemaSeq = 0;
let disposed = false;

function formatDsOptionLabel(ds: DataSourceResponse): string {
  const eng = ds.engine ? ENGINE_META[ds.engine].shortName : '?';
  const suffix =
    ds.shareScope === 'SharedReadOnly'
      ? ' · 只读源'
      : ds.shareScope === 'SharedReadWrite'
        ? ' · 公共'
        : '';
  return `[${eng}] ${ds.name ?? ds.id}${suffix}`;
}

function buildSnapshotFallbackOption(
  id?: string | null,
  name?: string | null,
  engine?: DbEngine | null,
): SelectOption[] {
  if (!id) return [];
  const cached = dsStore.byId(id);
  if (cached) return [{ label: formatDsOptionLabel(cached), value: id }];
  const eng = engine ? ENGINE_META[engine].shortName : '?';
  return [{ label: `[${eng}] ${name || id}`, value: id }];
}

function buildGroupedDsOptions(
  list: DataSourceResponse[],
  fallbackId?: string | null,
  fallbackName?: string | null,
  fallbackEngine?: DbEngine | null,
): (SelectOption | SelectGroupOption)[] {
  if (props.readonly) {
    return buildSnapshotFallbackOption(fallbackId, fallbackName, fallbackEngine);
  }
  const currentUserId = authStore.user?.id;
  const publicItems: SelectOption[] = [];
  const mineItems: SelectOption[] = [];
  const otherItems: SelectOption[] = [];

  for (const ds of list) {
    if (!ds.id) continue;
    const opt: SelectOption = { label: formatDsOptionLabel(ds), value: ds.id };
    if (ds.shareScope === 'SharedReadOnly' || ds.shareScope === 'SharedReadWrite') {
      publicItems.push(opt);
    } else if (!currentUserId || !ds.ownerUserId || ds.ownerUserId === currentUserId) {
      mineItems.push(opt);
    } else {
      otherItems.push(opt);
    }
  }

  const groups: (SelectOption | SelectGroupOption)[] = [];
  if (publicItems.length > 0) {
    groups.push({ type: 'group', label: '公共数据源', key: 'public', children: publicItems });
  }
  if (mineItems.length > 0) {
    groups.push({ type: 'group', label: '我的数据源', key: 'mine', children: mineItems });
  }
  if (otherItems.length > 0) {
    groups.push({ type: 'group', label: '其他成员私有', key: 'others', children: otherItems });
  }
  return groups;
}

/** 源数据源下拉：按「公共数据源 / 我的数据源」分组展示 */
const sourceDsOptions = computed(() =>
  buildGroupedDsOptions(
    dsStore.items,
    draft.sourceDataSourceId,
    props.snapshot?.sourceDataSourceName,
    props.snapshot?.sourceEngine,
  ),
);

/** 目标数据源下拉：自动过滤掉 shareScope === 'SharedReadOnly' 的公共只读源库，从源头杜绝选错目标库 */
const targetDsOptions = computed(() =>
  buildGroupedDsOptions(
    dsStore.items.filter((ds) => ds.shareScope !== 'SharedReadOnly' && ds.engine !== 'HttpApi'),
    draft.targetDataSourceId,
    props.snapshot?.targetDataSourceName,
    props.snapshot?.targetEngine,
  ),
);

const hiddenReadOnlyTargetCount = computed(
  () => dsStore.items.filter((ds) => ds.shareScope === 'SharedReadOnly').length,
);

const allowPreviewDdlButton = computed(() =>
  !props.readonly && props.showPreviewDdl !== false,
);
const isCustomSql = computed(() => draft.sourceKind === 'CustomSql');
const isHttpApi = computed(() => draft.sourceKind === 'HttpApi');

function createDefaultApiSourceConfig(): HttpApiSourceConfig {
  return {
    endpointPath: '',
    httpMethod: 'GET',
    headers: {},
    queryParameters: {},
    parameters: {},
    bodyTemplate: null,
    contentType: 'application/json',
    dataPath: '',
    unwindArrayPaths: [],
    preserveEmptyUnwindParent: false,
    flattenNestedObjects: true,
    columnNameSeparator: '_',
    fieldMappings: [],
    pagination: {
      mode: 'None',
      startPage: 1,
      pageSize: 100,
      maxPages: 1000,
      pageParamName: 'page',
      pageSizeParamName: 'pageSize',
      offsetParamName: 'offset',
      limitParamName: 'limit',
      cursorParamName: 'cursor',
      stopWhenEmpty: true,
      stopWhenLessThanPageSize: true,
      requestIntervalMs: 0,
    },
    schemaSampleSize: 20,
  };
}

function handleApiSchemaProbed(schema: TableSchemaResponse) {
  sourceSchemaInfo.value = schema;
  const cols = schema.columns ?? [];
  if (cols.length > 0 && (!draft.columnMappings || draft.columnMappings.length === 0)) {
    draft.columnMappings = cols.map((c) => ({
      sourceColumn: c.name ?? '',
      targetColumn: c.name ?? '',
      isIncluded: true,
      targetTypeOverride: null,
      defaultValueWhenNull: null,
    }));
  }
}
const normalizedQuerySql = computed(() => draft.sourceQuerySql?.trim() ?? '');
const hasQuerySqlInput = computed(() => normalizedQuerySql.value.length > 0);
const customSqlError = computed(() => (isCustomSql.value ? validateCustomQuerySql(draft.sourceQuerySql) : null));
const isQuerySqlDirty = computed(() =>
  Boolean(isCustomSql.value && lastParsedQuerySql.value && normalizedQuerySql.value !== lastParsedQuerySql.value),
);
const canParseQuerySql = computed(() =>
  Boolean(!props.readonly && isCustomSql.value && draft.sourceDataSourceId && hasQuerySqlInput.value && !customSqlError.value),
);

const sourceTableOptions = computed(() =>
  sourceTables.value.map((t) => ({ label: t.estimatedRowCount != null ? `${t.tableName} (~${t.estimatedRowCount.toLocaleString()} 行)` : t.tableName, value: t.tableName })),
);
const targetTableOptions = computed(() => targetTables.value.map((t) => ({ label: t.tableName, value: t.tableName })));
const sourceColumnOptions = computed(() => {
  const schemaCols = sourceSchemaInfo.value?.columns ?? [];
  if (schemaCols.length > 0) {
    return schemaCols.map((c) => ({ label: c.name ?? '', value: c.name ?? '' }));
  }
  const seen = new Set<string>();
  const fallback: SelectOption[] = [];
  for (const m of draft.columnMappings ?? []) {
    const col = m.sourceColumn?.trim();
    if (col && !seen.has(col)) {
      seen.add(col);
      fallback.push({ label: col, value: col });
    }
  }
  return fallback;
});
/** 无主键防呆护栏（AGENTS.md §4.4）：自定义 SQL 结果集或无物理主键源表未指定逻辑键时锁定全量覆盖，禁用全部增量模式 */
const isNoPkLocked = computed(() => {
  if (draft.logicalKeyColumns?.length) return false;
  if (isCustomSql.value) return true;
  return Boolean(sourceSchemaInfo.value && !sourceSchemaInfo.value.hasPrimaryKey);
});
const filterSqlError = computed(() => validateFilterSql(draft.parameterizedFilterSql));
const maxBatchMiB = computed({
  get: () => Math.max(1, Math.round((draft.maxBatchBytes ?? DEFAULT_MAX_BATCH_BYTES) / 1_048_576)),
  set: (mib: number | null) => { draft.maxBatchBytes = Math.max(1, mib ?? 32) * 1_048_576; },
});
const canPreviewDdl = computed(() => {
  if (!draft.sourceDataSourceId || !draft.targetDataSourceId || !draft.targetTable?.trim()) return false;
  return isCustomSql.value
    ? Boolean(hasQuerySqlInput.value && !customSqlError.value)
    : Boolean(draft.sourceTable?.trim());
});

watch(isNoPkLocked, (locked) => {
  if (locked && draft.syncMode !== 'FullOverwrite') draft.syncMode = 'FullOverwrite';
});

function buildAutoMappings(srcCols: TableSchemaResponse['columns'], tgtCols?: TableSchemaResponse['columns']): ColumnMapping[] {
  const tgtByLower = new Map<string, string>();
  for (const col of tgtCols ?? []) if (col.name) tgtByLower.set(col.name.toLowerCase(), col.name);
  return (srcCols ?? []).map((col) => {
    const src = col.name ?? '';
    return { sourceColumn: src, targetColumn: tgtByLower.get(src.toLowerCase()) ?? src, isIncluded: true, targetTypeOverride: null, defaultValueWhenNull: null };
  });
}

async function fetchTables(dsId: string, schema: string | null | undefined, side: 'source' | 'target'): Promise<boolean> {
  const seq = side === 'source' ? ++sourceTablesSeq : ++targetTablesSeq;
  const isLatest = () => !disposed && seq === (side === 'source' ? sourceTablesSeq : targetTablesSeq);
  const flag = side === 'source' ? loadingSourceTables : loadingTarget;
  flag.value = true;
  try {
    const res = await apiClient.GET('/api/datasources/{id}/tables', {
      params: { path: { id: dsId }, query: { schema: schema?.trim() || undefined, environmentKey: props.environmentKey || undefined } },
    });
    if (!isLatest()) return false;
    const list = unwrapApiResponse(res) ?? [];
    if (side === 'source') sourceTables.value = list;
    else targetTables.value = list;
    return true;
  } catch (err) {
    if (isLatest()) message.error(extractErrorMessage(err, `加载${side === 'source' ? '源' : '目标'}表列表失败`));
    return false;
  } finally {
    if (isLatest()) flag.value = false;
  }
}

async function fetchTableSchema(dsId: string, tableName: string, schema?: string | null): Promise<TableSchemaResponse> {
  const res = await apiClient.GET('/api/datasources/{id}/tables/{tableName}/schema', {
    params: { path: { id: dsId, tableName }, query: { schema: schema?.trim() || undefined, environmentKey: props.environmentKey || undefined } },
  });
  return unwrapApiResponse(res);
}

async function loadSourceSchema(rebuildMappings: boolean) {
  const seq = ++sourceSchemaSeq;
  const dsId = draft.sourceDataSourceId;
  const tableName = draft.sourceTable?.trim();
  if (!dsId || !tableName) {
    sourceSchemaInfo.value = null;
    loadingSourceSchema.value = false;
    return;
  }
  loadingSourceSchema.value = true;
  try {
    const info = await fetchTableSchema(dsId, tableName, draft.sourceSchema);
    if (disposed || seq !== sourceSchemaSeq) return;
    sourceSchemaInfo.value = info;
    if (rebuildMappings || !draft.columnMappings?.length) {
      draft.columnMappings = buildAutoMappings(info.columns, targetSchemaInfo.value?.columns);
    }
    if (isNoPkLocked.value && draft.syncMode !== 'FullOverwrite') {
      draft.syncMode = 'FullOverwrite';
    }
  } catch (err) {
    if (disposed || seq !== sourceSchemaSeq) return;
    sourceSchemaInfo.value = null;
    message.error(extractErrorMessage(err, '探查源表元数据失败'));
  } finally {
    if (!disposed && seq === sourceSchemaSeq) loadingSourceSchema.value = false;
  }
}

async function loadTargetSchemaIfExists() {
  const seq = ++targetSchemaSeq;
  const dsId = draft.targetDataSourceId;
  const table = draft.targetTable?.trim();
  if (!dsId || !table || !targetTables.value.some((t) => t.tableName.toLowerCase() === table.toLowerCase())) {
    targetSchemaInfo.value = null;
    return;
  }
  try {
    const info = await fetchTableSchema(dsId, table, draft.targetSchema);
    if (disposed || seq !== targetSchemaSeq) return;
    targetSchemaInfo.value = info;
  } catch {
    if (!disposed && seq === targetSchemaSeq) targetSchemaInfo.value = null;
  }
}

/** 刷新目标库表清单并联动刷新已存在目标表的列元数据（供目标 Schema 刷新按钮与 DDL 应用后回调复用） */
async function refreshTargetMetadata() {
  if (!draft.targetDataSourceId) return;
  const ok = await fetchTables(draft.targetDataSourceId, draft.targetSchema, 'target');
  if (ok) await loadTargetSchemaIfExists();
}

/**
 * 解析自定义只读 SQL 的结果集列元数据（POST /api/datasources/{id}/query/schema）：
 * 使用独立递增 querySchemaSeq 防止快速重解析或切回数据表模式时的乱序脏写。
 */
async function parseQuerySchema(rebuildMappings: boolean, silent = false) {
  const dsId = draft.sourceDataSourceId;
  const sql = normalizedQuerySql.value;
  if (!dsId) {
    if (!silent) message.warning('请先选择源数据源');
    return;
  }
  const sqlErr = validateCustomQuerySql(sql);
  if (sqlErr) {
    if (!silent) message.warning(sqlErr);
    return;
  }

  const seq = ++querySchemaSeq;
  parsingQuerySchema.value = true;
  try {
    const res = await apiClient.POST('/api/datasources/{id}/query/schema', {
      params: { path: { id: dsId } },
      body: { querySql: sql, environmentKey: props.environmentKey || null },
    });
    if (disposed || seq !== querySchemaSeq || draft.sourceKind !== 'CustomSql') return;
    const info = unwrapApiResponse(res);
    sourceSchemaInfo.value = info;
    lastParsedQuerySql.value = sql;
    if (rebuildMappings || !draft.columnMappings?.length) {
      draft.columnMappings = buildAutoMappings(info.columns, targetSchemaInfo.value?.columns);
    }
    if (isNoPkLocked.value && draft.syncMode !== 'FullOverwrite') {
      draft.syncMode = 'FullOverwrite';
    }
    if (!silent) {
      message.success(`已解析 ${info.columns?.length ?? 0} 个查询输出列`);
    }
  } catch (err) {
    if (disposed || seq !== querySchemaSeq) return;
    sourceSchemaInfo.value = null;
    lastParsedQuerySql.value = null;
    if (!silent) message.error(extractErrorMessage(err, '解析自定义 SQL 列结构失败'));
  } finally {
    if (!disposed && seq === querySchemaSeq) parsingQuerySchema.value = false;
  }
}

/** 切换源端类型（Table <-> CustomSql）时平滑清理不兼容的旧 Schema、列映射、逻辑键与水位线，杜绝状态残留 */
function handleSourceKindChange(kind: SyncSourceKind) {
  if (kind === (draft.sourceKind ?? 'Table')) return;
  sourceTablesSeq += 1;
  sourceSchemaSeq += 1;
  querySchemaSeq += 1;
  loadingSourceTables.value = false;
  loadingSourceSchema.value = false;
  parsingQuerySchema.value = false;

  draft.sourceKind = kind;
  draft.logicalKeyColumns = [];
  draft.watermarkColumn = null;
  draft.columnMappings = [];
  sourceTables.value = [];
  sourceSchemaInfo.value = null;
  lastParsedQuerySql.value = null;

  if (kind === 'CustomSql') {
    draft.sourceSchema = null;
    draft.sourceTable = '';
    draft.sourceQuerySql = draft.sourceQuerySql ?? '';
    if (draft.syncMode !== 'FullOverwrite') draft.syncMode = 'FullOverwrite';
  } else {
    draft.sourceQuerySql = null;
    draft.sourceTable = '';
    draft.sourceSchema = draft.sourceDataSourceId ? (dsStore.byId(draft.sourceDataSourceId)?.defaultSchema ?? null) : null;
    if (draft.sourceDataSourceId && !props.readonly) {
      void fetchTables(draft.sourceDataSourceId, draft.sourceSchema, 'source');
    }
  }
}

function handleSourceDsChange(id: string | null) {
  sourceTablesSeq += 1;
  sourceSchemaSeq += 1;
  querySchemaSeq += 1;
  loadingSourceTables.value = false;
  loadingSourceSchema.value = false;
  parsingQuerySchema.value = false;
  draft.sourceDataSourceId = id ?? '';
  // 切换源库时彻底清空旧表/旧查询列级配置，防止残留 logicalKeyColumns 绕过无主键防呆护栏（BUG-FE-04）。
  draft.logicalKeyColumns = [];
  draft.watermarkColumn = null;
  draft.columnMappings = [];
  sourceTables.value = [];
  sourceSchemaInfo.value = null;
  lastParsedQuerySql.value = null;
  if (isCustomSql.value) {
    draft.sourceSchema = null;
  } else {
    draft.sourceSchema = id ? (dsStore.byId(id)?.defaultSchema ?? null) : null;
    draft.sourceTable = '';
    if (id) void fetchTables(id, draft.sourceSchema, 'source');
  }
}

function handleSourceTableChange(tableName: string | null) {
  sourceSchemaSeq += 1;
  draft.sourceTable = tableName ?? '';
  // 切换源表时清空旧表逻辑主键、水位线列与列映射，待新表元数据返回后再重建并重新评估无主键锁定。
  draft.logicalKeyColumns = [];
  draft.watermarkColumn = null;
  draft.columnMappings = [];
  sourceSchemaInfo.value = null;
  const match = sourceTables.value.find((t) => t.tableName === tableName);
  if (match?.schemaName) draft.sourceSchema = match.schemaName;
  if (tableName && !draft.targetTable) draft.targetTable = tableName;
  void loadSourceSchema(true);
}

function handleTargetDsChange(id: string | null) {
  targetTablesSeq += 1;
  targetSchemaSeq += 1;
  draft.targetDataSourceId = id ?? '';
  draft.targetSchema = id ? (dsStore.byId(id)?.defaultSchema ?? null) : null;
  targetTables.value = [];
  targetSchemaInfo.value = null;
  if (id) void refreshTargetMetadata();
}

const buildPlanRequest = (): SchemaPlanRequest => ({
  sourceDataSourceId: draft.sourceDataSourceId,
  sourceKind: isHttpApi.value ? 'HttpApi' : (isCustomSql.value ? 'CustomSql' : 'Table'),
    sourceApiConfig: isHttpApi.value ? (draft.sourceApiConfig ?? null) : null,
  sourceSchema: isCustomSql.value ? null : (draft.sourceSchema?.trim() || null),
  sourceTable: draft.sourceTable?.trim() ?? '',
  sourceQuerySql: isCustomSql.value ? normalizedQuerySql.value : null,
  targetDataSourceId: draft.targetDataSourceId, targetSchema: draft.targetSchema?.trim() || null, targetTable: draft.targetTable?.trim() ?? '',
  environmentKey: props.environmentKey || null, syncMode: draft.syncMode ?? 'FullOverwrite', schemaSyncPolicy: draft.schemaSyncPolicy ?? 'AutoSyncSafeAdditive',
  logicalKeyColumns: [...(draft.logicalKeyColumns ?? [])], columnMappings: (draft.columnMappings ?? []).map((m) => ({ ...m })),
  oracleEmptyStringPolicy: draft.oracleEmptyStringPolicy ?? 'RelaxColumnNullability', highPrecisionNumericPolicy: draft.highPrecisionNumericPolicy ?? 'PassThroughAsStringOrRound',
});

function handleConfirm() {
  if (isCustomSql.value) {
    if (!draft.sourceDataSourceId) return message.warning('请选择源数据源');
    if (customSqlError.value) return message.warning(customSqlError.value);
  } else if (!draft.sourceDataSourceId || !draft.sourceTable?.trim()) {
    return message.warning('请选择源数据源和源表');
  }
  if (!draft.targetDataSourceId || !draft.targetTable?.trim()) return message.warning('请选择目标数据源并填写目标表名');
  if (draft.syncMode === 'IncrementalAppend' && !draft.watermarkColumn?.trim()) return message.warning('增量追加模式必须指定水位线列');
  if (filterSqlError.value) return message.warning(filterSqlError.value);
  if (!draft.batchSize || draft.batchSize < 1) return message.warning('批次大小必须大于 0');

  const mappings = draft.columnMappings ?? [];
  if (mappings.length > 0) {
    const includedMappings = mappings.filter((m) => m.isIncluded !== false);
    if (includedMappings.length === 0) return message.warning('请至少保留 1 个纳入同步的列');
    const missingTarget = includedMappings.find((m) => !m.targetColumn?.trim());
    if (missingTarget) {
      return message.warning(`源列「${missingTarget.sourceColumn || '未命名'}」已纳入同步，目标列名不能为空`);
    }
  }

  if (isHttpApi.value && !draft.sourceApiConfig?.endpointPath?.trim()) {
    return message.warning('HTTP API 模式必须填写接口端点路径');
  }

  emit('save', {
    ...draft,
    title: draft.title?.trim() || null,
    description: draft.description?.trim() || null,
    sourceKind: isHttpApi.value ? 'HttpApi' : (isCustomSql.value ? 'CustomSql' : 'Table'),
    sourceSchema: (isCustomSql.value || isHttpApi.value) ? null : (draft.sourceSchema?.trim() || null),
    sourceTable: draft.sourceTable?.trim() ?? '',
    sourceQuerySql: isCustomSql.value ? normalizedQuerySql.value : null,
    sourceApiConfig: isHttpApi.value ? (draft.sourceApiConfig ?? createDefaultApiSourceConfig()) : null,
    targetSchema: draft.targetSchema?.trim() || null, targetTable: draft.targetTable.trim(),
    parameterizedFilterSql: draft.parameterizedFilterSql?.trim() || null, watermarkColumn: draft.watermarkColumn?.trim() || null,
    logicalKeyColumns: [...(draft.logicalKeyColumns ?? [])],
    columnMappings: mappings.map((m) => ({ ...m, targetColumn: m.targetColumn?.trim() ?? '' })),
  });
  emit('update:show', false);
}

watch(() => [props.show, props.task] as const, ([visible, incoming]) => {
  sourceTablesSeq += 1;
  targetTablesSeq += 1;
  sourceSchemaSeq += 1;
  targetSchemaSeq += 1;
  querySchemaSeq += 1;
  loadingSourceTables.value = false;
  loadingSourceSchema.value = false;
  parsingQuerySchema.value = false;
  if (!visible || !incoming) return;
  const incomingKind: SyncSourceKind = incoming.sourceKind ?? 'Table';
  Object.assign(draft, {
    id: incoming.id ?? null, title: incoming.title ?? '', description: incoming.description ?? '', executionStage: incoming.executionStage ?? 1, isEnabled: incoming.isEnabled ?? true,
    sourceDataSourceId: incoming.sourceDataSourceId ?? '', sourceKind: incomingKind,
    sourceSchema: incomingKind === 'CustomSql' ? null : (incoming.sourceSchema ?? null),
    sourceTable: incoming.sourceTable ?? '',
    sourceQuerySql: incomingKind === 'CustomSql' ? (incoming.sourceQuerySql ?? '') : null,
    sourceApiConfig: incomingKind === 'HttpApi' ? (incoming.sourceApiConfig ? JSON.parse(JSON.stringify(incoming.sourceApiConfig)) : createDefaultApiSourceConfig()) : null,
    parameterizedFilterSql: incoming.parameterizedFilterSql ?? null, targetDataSourceId: incoming.targetDataSourceId ?? '',
    targetSchema: incoming.targetSchema ?? null, targetTable: incoming.targetTable ?? '', syncMode: incoming.syncMode ?? 'FullOverwrite',
    schemaSyncPolicy: incoming.schemaSyncPolicy ?? 'AutoSyncSafeAdditive', batchSize: incoming.batchSize ?? props.defaultBatchSize ?? DEFAULT_BATCH_SIZE,
    maxBatchBytes: incoming.maxBatchBytes ?? DEFAULT_MAX_BATCH_BYTES, watermarkColumn: incoming.watermarkColumn ?? null,
    lastWatermarkValue: incoming.lastWatermarkValue ?? null, resetWatermark: incoming.resetWatermark ?? false,
    logicalKeyColumns: [...(incoming.logicalKeyColumns ?? [])], columnMappings: (incoming.columnMappings ?? []).map((m) => ({ ...m })),
    oracleEmptyStringPolicy: incoming.oracleEmptyStringPolicy ?? 'RelaxColumnNullability', highPrecisionNumericPolicy: incoming.highPrecisionNumericPolicy ?? 'PassThroughAsStringOrRound',
  });
  customBatchMode.value = !BATCH_SIZE_PRESETS.includes((draft.batchSize ?? DEFAULT_BATCH_SIZE) as 1000 | 2000 | 5000 | 10000);
  const srcEngine = dsStore.byId(draft.sourceDataSourceId)?.engine ?? props.snapshot?.sourceEngine;
  const tgtEngine = dsStore.byId(draft.targetDataSourceId)?.engine ?? props.snapshot?.targetEngine;
  expandedAdvanced.value = srcEngine === 'Oracle' || tgtEngine === 'Oracle' ? ['advanced'] : [];
  sourceTables.value = []; targetTables.value = [];
  sourceSchemaInfo.value = null; targetSchemaInfo.value = null;
  lastParsedQuerySql.value = null;
  // 只读快照模式绝不发起实时数据源表列表/Schema/SQL 列探查请求，杜绝 Viewer 与非归属运维撞 403。
  if (!props.readonly) {
    if (incomingKind === 'CustomSql') {
      if (draft.sourceDataSourceId && normalizedQuerySql.value && !validateCustomQuerySql(draft.sourceQuerySql)) {
        void parseQuerySchema(false, true);
      }
    } else if (draft.sourceDataSourceId) {
      void fetchTables(draft.sourceDataSourceId, draft.sourceSchema, 'source');
      if (draft.sourceTable) void loadSourceSchema(false);
    }
    if (draft.targetDataSourceId) void refreshTargetMetadata();
  }
}, { immediate: true });

onUnmounted(() => {
  disposed = true;
  sourceTablesSeq += 1;
  targetTablesSeq += 1;
  sourceSchemaSeq += 1;
  targetSchemaSeq += 1;
  querySchemaSeq += 1;
});

defineExpose({ refreshTargetMetadata });
</script>

<template>
  <!-- 表单抽屉禁止点击遮罩关闭（mask-closable=false），避免误点空白丢失列映射配置 -->
  <NDrawer :show="show" :width="680" placement="right" :mask-closable="false" :close-on-esc="false" @update:show="(v) => emit('update:show', v)" @after-leave="emit('after-leave')">
    <NDrawerContent :title="readonly ? '查看表同步任务' : (draft.id ? '编辑表同步任务' : '添加表同步任务')" closable>
      <div class="drawer-sections">
        <NAlert v-if="readonly" type="info" :bordered="false">
          当前为只读快照查看模式，可浏览源/目标表配置、同步策略与字段映射，无法修改配置。
        </NAlert>
        <section class="drawer-sec" :class="{ 'drawer-sec--readonly': readonly }">
          <div class="source-kind-header">
            <h4 class="section-title">1. 源与目标配置</h4>
            <div class="source-kind-switch">
              <span class="source-kind-label">源端类型</span>
              <NRadioGroup
                :value="draft.sourceKind ?? 'Table'"
                size="small"
                :disabled="readonly"
                @update:value="handleSourceKindChange"
              >
                <NRadioButton v-for="opt in SYNC_SOURCE_KIND_OPTIONS" :key="opt.value" :value="opt.value">
                  {{ opt.label }}
                </NRadioButton>
              </NRadioGroup>
            </div>
          </div>

          <div class="grid-2">
            <div class="field">
              <label>Job 标题</label>
              <NInput
                v-model:value="draft.title"
                size="small"
                :disabled="readonly"
                maxlength="128"
                clearable
                placeholder="默认 State N（如 State 1）"
              />
            </div>
            <div class="field">
              <label>描述</label>
              <NInput
                v-model:value="draft.description"
                size="small"
                :disabled="readonly"
                maxlength="512"
                clearable
                placeholder="可选，默认为空"
              />
            </div>
          </div>

          <div class="grid-2">
            <div class="field">
              <label>源数据源 *</label>
              <NSelect size="small" filterable :disabled="readonly" :value="draft.sourceDataSourceId || null" :options="sourceDsOptions" placeholder="选择源库" @update:value="handleSourceDsChange" />
            </div>
            <template v-if="!isCustomSql && !isHttpApi">
              <div class="field"><label>源 Schema</label><NSpace :size="6" :wrap="false"><NInput v-model:value="draft.sourceSchema" size="small" :disabled="readonly" class="mono" placeholder="留空默认" /><NButton size="small" secondary :loading="loadingSource" :disabled="readonly || !draft.sourceDataSourceId" @click="fetchTables(draft.sourceDataSourceId!, draft.sourceSchema, 'source')"><template #icon><RefreshCw :size="13" /></template></NButton></NSpace></div>
              <div class="field"><label>源表 *</label><NSelect size="small" filterable tag :disabled="readonly" :loading="loadingSource" :value="draft.sourceTable || null" :options="sourceTableOptions" placeholder="选择或输入源表名" @update:value="handleSourceTableChange" /></div>
            </template>
            <template v-else>
              <div class="field">
                <label>查询标识名称（可选）</label>
                <NInput v-model:value="draft.sourceTable" size="small" :disabled="readonly" class="mono" clearable placeholder="可选，留空自动命名为 [SQL] 目标表名" />
              </div>
            </template>
          </div>

          <HttpApiTaskConfigPanel
            v-if="isHttpApi && draft.sourceApiConfig"
            :model-value="draft.sourceApiConfig"
            :source-data-source-id="draft.sourceDataSourceId"
            :environment-key="environmentKey"
            :target-table="draft.targetTable"
            :readonly="readonly"
            @update:model-value="(val) => (draft.sourceApiConfig = val)"
            @schema-probed="handleApiSchemaProbed"
          />

          <div v-if="isCustomSql" class="sql-editor-block">
            <div class="sql-editor-header">
              <div class="sql-editor-title">
                <label>自定义 SQL 查询语句 *</label>
                <span class="muted-text tabular-nums sql-char-count">{{ normalizedQuerySql.length }} / {{ MAX_CUSTOM_QUERY_SQL_LENGTH }}</span>
              </div>
              <NButton
                v-if="!readonly"
                size="tiny"
                type="primary"
                secondary
                :loading="parsingQuerySchema"
                :disabled="!canParseQuerySql"
                @click="parseQuerySchema(true)"
              >
                <template #icon><Play :size="12" /></template>
                解析查询列
              </NButton>
            </div>
            <NInput
              v-model:value="draft.sourceQuerySql"
              type="textarea"
              :rows="6"
              :readonly="readonly"
              class="mono sql-editor-input"
              :status="!readonly && hasQuerySqlInput && customSqlError ? 'error' : undefined"
              placeholder="仅支持只读 SELECT / WITH 查询（不含分号），例如：&#10;SELECT o.id, o.order_no, c.name AS customer_name, o.updated_at&#10;FROM orders o&#10;INNER JOIN customers c ON c.id = o.customer_id&#10;WHERE o.status = 1"
            />
            <span v-if="!readonly && hasQuerySqlInput && customSqlError" class="err-hint">{{ customSqlError }}</span>
            <span v-else-if="!readonly && hasQuerySqlInput && !customSqlError" class="sql-valid-hint">
              只读 SQL 语法预检通过，点击「解析查询列」自动识别列结构并填充映射
            </span>
            <span v-else-if="!readonly" class="muted-text sql-syntax-tip">
              仅支持单条只读 SELECT / WITH 查询（≤ {{ MAX_CUSTOM_QUERY_SQL_LENGTH }} 字符），严禁分号 (;)、# / /*! 注释或写操作
            </span>
            <div v-if="!readonly && isQuerySqlDirty" class="sql-dirty-bar">
              SQL 已修改，请重新点击「解析查询列」以同步列映射与类型
            </div>
          </div>

          <div class="grid-2">
            <div class="field">
              <label>目标数据源 *</label>
              <NSelect size="small" filterable :disabled="readonly" :value="draft.targetDataSourceId || null" :options="targetDsOptions" placeholder="选择目标库" @update:value="handleTargetDsChange" />
              <span v-if="!readonly && hiddenReadOnlyTargetCount > 0" class="muted-text ds-filter-hint">
                已自动过滤 {{ hiddenReadOnlyTargetCount }} 个公共只读源库（不可作目标写入）
              </span>
            </div>
            <div class="field"><label>目标 Schema</label><NSpace :size="6" :wrap="false"><NInput v-model:value="draft.targetSchema" size="small" :disabled="readonly" class="mono" placeholder="留空默认" /><NButton size="small" secondary :loading="loadingTarget" :disabled="readonly || !draft.targetDataSourceId" aria-label="刷新目标表列表" @click="refreshTargetMetadata"><template #icon><RefreshCw :size="13" /></template></NButton></NSpace></div>
            <div class="field"><label>目标表（选已有或键入新表）*</label><NSelect size="small" filterable tag :disabled="readonly" :loading="loadingTarget" :value="draft.targetTable || null" :options="targetTableOptions" :placeholder="isCustomSql ? '输入或选择目标表名' : '默认同源表名'" @update:value="(v) => { draft.targetTable = v ?? ''; void loadTargetSchemaIfExists(); }" /></div>
          </div>

          <div v-if="sourceSchemaInfo" class="meta-pills">
            <template v-if="isCustomSql">
              <NTag size="small" :bordered="false" type="warning">无物理主键（自定义 SQL）</NTag>
              <NTag v-if="lastParsedQuerySql && !isQuerySqlDirty" size="small" :bordered="false" type="success">列结构已解析</NTag>
            </template>
            <template v-else>
              <NTag size="small" :bordered="false" :type="sourceSchemaInfo.hasPrimaryKey ? 'info' : 'warning'">{{ sourceSchemaInfo.hasPrimaryKey ? `PK: ${(sourceSchemaInfo.primaryKeyColumnNames ?? []).join(', ')}` : '无物理主键' }}</NTag>
              <NTag v-if="sourceSchemaInfo.autoIncrementColumnName" size="small" :bordered="false" type="success">自增: {{ sourceSchemaInfo.autoIncrementColumnName }}</NTag>
              <NTag v-if="sourceSchemaInfo.currentMaxAutoIncrementValue != null" size="small" :bordered="false" class="mono">MaxID: {{ sourceSchemaInfo.currentMaxAutoIncrementValue }}</NTag>
            </template>
            <span class="muted-text tabular-nums">共 {{ sourceSchemaInfo.columns?.length ?? 0 }} 列</span>
          </div>
        </section>

        <section class="drawer-sec" :class="{ 'drawer-sec--readonly': readonly }">
          <h4 class="section-title">2. 同步策略与批次</h4>
          <NAlert v-if="isCustomSql && !(draft.logicalKeyColumns?.length)" type="info" :bordered="false">
            自定义 SQL 结果集无物理主键：默认全量覆盖；如需增量合并/追加，请在下方指定逻辑主键列（及水位线列）。
          </NAlert>
          <NAlert v-else-if="!isCustomSql && isNoPkLocked" type="warning" :bordered="false">源表无物理主键且未指定逻辑键，已锁定为「全量覆盖」并禁用增量追加与增量合并；指定逻辑键后可解锁。</NAlert>
          <div class="grid-2">
            <div class="field">
              <label>同步模式</label>
              <NRadioGroup :value="draft.syncMode ?? 'FullOverwrite'" size="small" :disabled="readonly" @update:value="(v: SyncMode) => (draft.syncMode = v)">
                <NRadioButton v-for="opt in SYNC_MODE_OPTIONS" :key="opt.value" :value="opt.value" :disabled="readonly || (isNoPkLocked && opt.value !== 'FullOverwrite')">{{ opt.label }}</NRadioButton>
              </NRadioGroup>
              <span v-if="draft.syncMode === 'FullOverwrite'" class="muted-text">采用影子临时表原子置换，中途失败不损毁生产表</span>
            </div>
            <div class="field"><label>表结构同步策略</label><NSelect v-model:value="draft.schemaSyncPolicy" size="small" :disabled="readonly" :options="schemaPolicyOptions" /></div>
            <div class="field"><label>逻辑主键列（无物理主键时解锁增量）</label><NSelect v-model:value="draft.logicalKeyColumns" size="small" :disabled="readonly" multiple filterable clearable :options="sourceColumnOptions" placeholder="可选，替代物理主键" /></div>
            <div class="field"><label>水位线列 {{ draft.syncMode === 'IncrementalAppend' ? '*（增量追加必填）' : '（可选）' }}</label><NSelect v-model:value="draft.watermarkColumn" size="small" :disabled="readonly" filterable clearable :options="sourceColumnOptions" placeholder="如 updated_at / id" :status="draft.syncMode === 'IncrementalAppend' && !draft.watermarkColumn ? 'error' : undefined" /></div>
          </div>
          <div v-if="draft.id && draft.lastWatermarkValue" class="watermark-bar">
            <span class="muted-text">当前水位线：<code class="mono">{{ draft.lastWatermarkValue }}</code></span>
            <NSpace v-if="!readonly" :size="6" align="center"><span class="muted-text">保存时重置</span><NSwitch v-model:value="draft.resetWatermark" size="small" /></NSpace>
          </div>
          <div class="grid-2">
            <div class="field">
              <label>单批行数 (BatchSize)</label>
              <NSpace :size="6" align="center" :wrap="true">
                <NButton v-for="p in BATCH_SIZE_PRESETS" :key="p" size="tiny" :disabled="readonly" :type="!customBatchMode && draft.batchSize === p ? 'primary' : 'default'" :secondary="customBatchMode || draft.batchSize !== p" @click="() => { customBatchMode = false; draft.batchSize = p; }">{{ p }}</NButton>
                <NButton size="tiny" :disabled="readonly" :type="customBatchMode ? 'primary' : 'default'" :secondary="!customBatchMode" @click="customBatchMode = true">自定义</NButton>
                <NInputNumber v-if="customBatchMode" v-model:value="draft.batchSize" size="tiny" :disabled="readonly" :min="1" :max="100000" style="width: 92px" />
              </NSpace>
            </div>
            <div class="field"><label>单批内存上限 (MiB，默认 32)</label><NInputNumber v-model:value="maxBatchMiB" size="small" :disabled="readonly" :min="1" :max="256" /></div>
          </div>
          <div class="field">
            <label>源表过滤条件（无需写 WHERE，严禁分号/注释/DDL）</label>
            <NInput v-model:value="draft.parameterizedFilterSql" size="small" :disabled="readonly" class="mono" clearable placeholder="例如：is_deleted = 0 AND tenant_id = 1001" :status="filterSqlError ? 'error' : undefined" />
            <span v-if="filterSqlError" class="err-hint">{{ filterSqlError }}</span>
          </div>
          <NCollapse v-model:expanded-names="expandedAdvanced">
            <NCollapseItem title="高级方言兼容策略（Oracle 空串 / 超长高精度数值）" name="advanced">
              <div class="grid-2">
                <div class="field"><label>Oracle 空字符串策略</label><NSelect v-model:value="draft.oracleEmptyStringPolicy" size="small" :disabled="readonly" :options="oraclePolicyOptions" /></div>
                <div class="field"><label>高精度数值策略 (&gt;28 位)</label><NSelect v-model:value="draft.highPrecisionNumericPolicy" size="small" :disabled="readonly" :options="highPrecisionOptions" /></div>
              </div>
            </NCollapseItem>
          </NCollapse>
        </section>

        <section class="drawer-sec" :class="{ 'drawer-sec--readonly': readonly }">
          <h4 class="section-title">3. 字段映射与类型覆盖</h4>
          <div :class="{ 'mapping-readonly': readonly }">
            <ColumnMappingTable
              :model-value="draft.columnMappings ?? []"
              :source-columns="sourceSchemaInfo?.columns ?? []"
              :target-columns="targetSchemaInfo?.columns ?? []"
              :empty-text="isCustomSql ? '请先输入自定义 SQL 并点击「解析查询列」以加载字段映射；若留空则同步全部查询输出列。' : undefined"
              @update:model-value="(v) => { if (!readonly) draft.columnMappings = v; }"
            />
          </div>
        </section>
      </div>
      <template #footer>
        <div class="drawer-footer">
          <NButton v-if="allowPreviewDdlButton" size="small" secondary :disabled="!canPreviewDdl" @click="emit('preview-ddl', buildPlanRequest())"><template #icon><FileCode2 :size="14" /></template>预览目标表 DDL</NButton>
          <span v-else />
          <div class="drawer-footer-actions">
            <NButton size="small" @click="emit('update:show', false)">{{ readonly ? '关闭' : '取消' }}</NButton>
            <NButton v-if="!readonly" size="small" type="primary" :disabled="Boolean(filterSqlError) || (isCustomSql && hasQuerySqlInput && Boolean(customSqlError))" @click="handleConfirm">确定</NButton>
          </div>
        </div>
      </template>
    </NDrawerContent>
  </NDrawer>
</template>

<style scoped>
.drawer-sections { display: flex; flex-direction: column; gap: 15px; }
.drawer-sec { display: flex; flex-direction: column; gap: 8px; }
.source-kind-header { display: flex; align-items: center; justify-content: space-between; gap: 10px; flex-wrap: wrap; }
.source-kind-switch { display: inline-flex; align-items: center; gap: 8px; }
.source-kind-label { font-size: 12px; font-weight: 500; color: var(--text-secondary); }
.sql-editor-block { display: flex; flex-direction: column; gap: 6px; padding: 10px 12px; border-radius: var(--radius-md); background-color: var(--bg-surface-muted); border: 1px solid var(--border-color); }
.sql-editor-header { display: flex; align-items: center; justify-content: space-between; gap: 8px; flex-wrap: wrap; }
.sql-editor-title { display: inline-flex; align-items: center; gap: 8px; }
.sql-editor-title label { font-size: 12px; font-weight: 500; color: var(--text-secondary); }
.sql-char-count { font-size: 11px; }
.sql-editor-input :deep(textarea) { font-family: var(--font-mono); font-size: 12.5px; line-height: 1.55; }
.sql-valid-hint { font-size: 11.5px; color: var(--status-success-fg); }
.sql-syntax-tip { font-size: 11.5px; }
.sql-dirty-bar { padding: 6px 10px; border-radius: var(--radius-sm); background-color: var(--status-warning-bg); color: var(--status-warning-fg); font-size: 12px; }
.grid-2 { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px 12px; }
.field { display: flex; flex-direction: column; gap: 4px; }
.field label { font-size: 12px; font-weight: 500; color: var(--text-secondary); }
.ds-filter-hint { font-size: 11px; }
.meta-pills { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; padding: 6px 10px; border-radius: var(--radius-md); background-color: var(--bg-surface-muted); border: 1px solid var(--border-color); }
.watermark-bar { display: flex; align-items: center; justify-content: space-between; padding: 6px 10px; border-radius: var(--radius-md); background-color: var(--status-warning-bg); color: var(--status-warning-fg); font-size: 12px; }
.err-hint { font-size: 12px; color: var(--status-error-fg); }
.mapping-readonly { pointer-events: none; opacity: 0.85; }
</style>
