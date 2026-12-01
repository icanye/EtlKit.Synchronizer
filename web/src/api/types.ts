import type { components, paths } from './schema';
import type { ProblemDetails } from './problemDetails';

export type { components, paths, ProblemDetails };

type Schemas = components['schemas'];

/* ===================== 领域枚举类型（严格派生自 OpenAPI） ===================== */
export type DbEngine = Schemas['DbEngine'];
export type SyncMode = Schemas['SyncMode'];
export type SyncSourceKind = Schemas['SyncSourceKind'];
export type SyncRunStatus = Schemas['SyncRunStatus'];
export type SchemaSyncPolicy = Schemas['SchemaSyncPolicy'];
export type SchemaDiffType = Schemas['SchemaDiffType'];
export type CanonicalDataType = Schemas['CanonicalDataType'];
export type OracleEmptyStringPolicy = Schemas['OracleEmptyStringPolicy'];
export type HighPrecisionNumericPolicy = Schemas['HighPrecisionNumericPolicy'];
export type UserRole = Schemas['UserRole'];
export type DataSourceShareScope = Schemas['DataSourceShareScope'];
export type SyncJobGrantPermission = Schemas['SyncJobGrantPermission'];
export type ResourceAccessLevel = Schemas['ResourceAccessLevel'];
export type MetadataDbProvider = Schemas['MetadataDbProvider'];

/* ===================== 身份认证与用户管理 DTO ===================== */
export type AuthUserResponse = Schemas['AuthUserResponse'];
export type AuthLoginResponse = Schemas['AuthLoginResponse'];
/** 从路径契约派生认证/用户请求与初始化响应类型，确保 npm run api:gen 再生时兼容任意 DTO 类名 */
export type AuthBootstrapStatusResponse =
  paths['/api/auth/bootstrap-status']['get']['responses'][200]['content']['application/json'];
export type SetupInitialAdminRequest =
  paths['/api/auth/setup']['post']['requestBody']['content']['application/json'];
export type MetadataDatabaseSetupRequest =
  paths['/api/auth/setup/test-database']['post']['requestBody']['content']['application/json'];
export type MetadataDatabaseTestResponse =
  paths['/api/auth/setup/test-database']['post']['responses'][200]['content']['application/json'];
export type AuthLoginRequest =
  paths['/api/auth/login']['post']['requestBody']['content']['application/json'];
export type ChangePasswordRequest =
  paths['/api/auth/change-password']['post']['requestBody']['content']['application/json'];
export type ShareableUserResponse =
  paths['/api/auth/shareable-users']['get']['responses'][200]['content']['application/json'][number];
export type CreateUserRequest =
  paths['/api/users']['post']['requestBody']['content']['application/json'];
export type UpdateUserRequest =
  paths['/api/users/{id}/update']['post']['requestBody']['content']['application/json'];
export type SetUserStatusRequest =
  paths['/api/users/{id}/status']['post']['requestBody']['content']['application/json'];
export type ResetUserPasswordRequest =
  paths['/api/users/{id}/reset-password']['post']['requestBody']['content']['application/json'];
export type SyncUserGrantsRequest =
  paths['/api/users/{id}/grants/sync']['post']['requestBody']['content']['application/json'];
export type TransferAssetsRequest =
  paths['/api/users/{id}/transfer-assets']['post']['requestBody']['content']['application/json'];
export type TransferAssetsResponse =
  paths['/api/users/{id}/transfer-assets']['post']['responses'][200]['content']['application/json'];

/* ===================== 环境管理 DTO ===================== */
export type EnvironmentResponse = Schemas['EnvironmentResponse'];
export type UpsertEnvironmentRequest = Schemas['UpsertEnvironmentRequest'];

/* ===================== 数据源与驱动参数 DTO ===================== */
export type DataSourceResponse = Schemas['DataSourceResponse'];
export type UpsertDataSourceRequest = Schemas['UpsertDataSourceRequest'];
/** 保存前临时测通请求体：从路径契约派生以兼容后端 OpenAPI 重生时的任意 DTO 命名 */
export type TestAdHocDataSourceRequest =
  paths['/api/datasources/test']['post']['requestBody']['content']['application/json'];
export type DiscoverDatabasesRequest = Schemas['DiscoverDatabasesRequest'];
export type DiscoverDatabasesResponse = Schemas['DiscoverDatabasesResponse'];
export type DriverProfileOptionsDto = Schemas['DriverProfileOptionsDto'];
export type DorisDriverOptionsDto = Schemas['DorisDriverOptionsDto'];
export type DorisDriverOptions = NonNullable<DorisDriverOptionsDto>;
export type HttpApiAuthMode = Schemas['HttpApiAuthMode'];
export type HttpApiAuthInjectLocation = Schemas['HttpApiAuthInjectLocation'];
export type HttpApiPaginationMode = Schemas['HttpApiPaginationMode'];
export type HttpApiAuthOptionsDto = Schemas['HttpApiAuthOptionsDto'];
export type HttpApiDriverOptionsDto = Schemas['HttpApiDriverOptionsDto'];
export type HttpApiSourceConfig = Schemas['HttpApiSourceConfig'];
export type HttpApiPaginationOptions = Schemas['HttpApiPaginationOptions'];
export type ApiFieldMapping = Schemas['ApiFieldMapping'];
export type InspectApiSchemaRequest = Schemas['InspectApiSchemaRequest'];
export type InspectApiSchemaResponse = Schemas['InspectApiSchemaResponse'];
export type ConnectionTestResult = Schemas['ConnectionTestResult'];

/* ===================== 元数据探查与表结构同步 DTO ===================== */
export type TableSummary = Schemas['TableSummary'];
export type ColumnSchema = Schemas['ColumnSchema'];
export type TableSchema = Schemas['TableSchema'];
export type TableSchemaResponse = Schemas['TableSchemaResponse'];
/** 自定义只读 SQL 列结构探查请求体：从路径契约派生以兼容后端 OpenAPI 重生 */
export type InspectQuerySchemaRequest =
  paths['/api/datasources/{id}/query/schema']['post']['requestBody']['content']['application/json'];
export type ColumnMapping = Schemas['ColumnMapping'];
export type SchemaDiffItem = Schemas['SchemaDiffItem'];
export type SchemaPlanRequest = Schemas['SchemaPlanRequest'];
export type SchemaApplyRequest = Schemas['SchemaApplyRequest'];
export type SchemaPlanResponse = Schemas['SchemaPlanResponse'];

/* ===================== 同步作业与表任务 DTO ===================== */
export type SyncJobSummaryResponse = Schemas['SyncJobSummaryResponse'];
export type PagedJobsResponse = Schemas['PagedJobsResponse'];
export type JobDataSourceRefResponse = NonNullable<SyncJobSummaryResponse['sourceDataSources']>[number];
export type JobTaskSummaryResponse = Schemas['JobTaskSummaryResponse'];
export type SyncJobDetailResponse = Schemas['SyncJobDetailResponse'];
/** 从 SyncJobDetailResponse.tasks 派生单表任务响应类型，兼容后端 DTO 命名演进并包含源/目标只读快照字段 */
export type SyncTableTaskResponse = NonNullable<SyncJobDetailResponse['tasks']>[number];
export type SyncTableTask = SyncTableTaskResponse;
export type UpsertSyncJobRequest = Schemas['UpsertSyncJobRequest'];
export type UpsertSyncTableTaskRequest = Schemas['UpsertSyncTableTaskRequest'];
export type SetJobEnabledRequest = Schemas['SetJobEnabledRequest'];
export type SyncJobGrantResponse =
  paths['/api/jobs/{id}/grants']['get']['responses'][200]['content']['application/json'][number];
export type UpsertSyncJobGrantRequest =
  paths['/api/jobs/{id}/grants']['post']['requestBody']['content']['application/json'];
export type TransferOwnerRequest =
  paths['/api/jobs/{id}/transfer-owner']['post']['requestBody']['content']['application/json'];

/* ===================== 运行监控与取消 DTO ===================== */
export type SyncRunSummaryResponse = Schemas['SyncRunSummaryResponse'];
export type SyncRunDetailResponse = Schemas['SyncRunDetailResponse'];
export type SyncTableRunLog = Schemas['SyncTableRunLog'];
export type PagedRunsResponse = Schemas['PagedRunsResponse'];
export type CancelRunResponse = Schemas['CancelRunResponse'];
export type ActiveRunsCountResponse =
  paths['/api/runs/active-count']['get']['responses'][200]['content']['application/json'];

/* ===================== 全局导入导出 DTO ===================== */
export type TransferSecretMode = Schemas['TransferSecretMode'];
export type TransferConflictPolicy = Schemas['TransferConflictPolicy'];
export type TransferSelection = Schemas['TransferSelection'];
export type TransferBundlePayloadCounts = Schemas['TransferBundlePayloadCounts'];
export type TransferBundle = Schemas['TransferBundle'];
export type TransferExportRequest = Schemas['TransferExportRequest'];
export type TransferImportRequest = Schemas['TransferImportRequest'];
export type TransferModuleStats = Schemas['TransferModuleStats'];
export type TransferPreviewResponse = Schemas['TransferPreviewResponse'];
export type TransferImportResultResponse = Schemas['TransferImportResultResponse'];

/* ===================== 健康检查响应 ===================== */
export interface HealthStatusResponse {
  status: string;
  timestampUtc: string;
  activeRuns: number;
}

/**
 * 类型窄化工具：
 * .NET 9 OpenAPI 生成器在复用 IReadOnlyList<SchemaDiffItem> 时会将 blockingDiffs/diffs 标为 unknown[]，
 * 此处集中完成结构校验与类型收窄，避免业务弹窗散落不安全的 as 断言。
 */
export function toSchemaDiffItems(items?: readonly unknown[]): SchemaDiffItem[] {
  if (!Array.isArray(items)) {
    return [];
  }
  return items.filter(
    (item): item is SchemaDiffItem => Boolean(item) && typeof item === 'object',
  );
}
