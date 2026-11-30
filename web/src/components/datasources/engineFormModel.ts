import type { SelectOption } from 'naive-ui';
import type {
  DataSourceResponse,
  DataSourceShareScope,
  DbEngine,
  DiscoverDatabasesRequest,
  DorisDriverOptions,
  HttpApiAuthInjectLocation,
  HttpApiAuthMode,
  TestAdHocDataSourceRequest,
  UpsertDataSourceRequest,
} from '@/api/types';
import { DB_ENGINES, ENGINE_META, validateEndpointFieldValue } from '@/constants/engines';

/** 所有数据库引擎表单视图模型共享的基础结构化连接字段（严禁包含原始连接串） */
export interface BaseEngineFormModel {
  name: string;
  environmentKey: string | null;
  /** 共享范围（仅管理员可配置：创建者私有 / 公共只读 / 公共可读写） */
  shareScope: DataSourceShareScope;
  host: string;
  port: number;
  databaseName: string;
  defaultSchema: string;
  username: string;
  /** 只写密码：编辑态初始永远为空串，未改动时提交 null 保留原密文 */
  password: string;
  connectTimeoutSeconds: number;
  commandTimeoutSeconds: number | null;
  batchSizeOverride: number | null;
  useSsl: boolean;
  trustServerCertificate: boolean;
  extraSafeParameters: Record<string, string>;
}

/** SQL Server 独立表单视图模型 */
export interface SqlServerFormModel extends BaseEngineFormModel {
  engine: 'SqlServer';
}

/** MySQL 独立表单视图模型（独占 trustedForLocalInfile 安全门控字段） */
export interface MySqlFormModel extends BaseEngineFormModel {
  engine: 'MySql';
  trustedForLocalInfile: boolean;
}

/** Apache Doris 独立表单视图模型（独占 Stream Load 与 beHostMap 配置，不含 LOCAL INFILE） */
export interface DorisFormModel extends BaseEngineFormModel {
  engine: 'Doris';
  doris: Required<Omit<DorisDriverOptions, 'beHostMap'>> & {
    beHostMap: Record<string, string>;
  };
}

/** Oracle 独立表单视图模型 */
export interface OracleFormModel extends BaseEngineFormModel {
  engine: 'Oracle';
}

/** PostgreSQL 独立表单视图模型 */
export interface PostgresFormModel extends BaseEngineFormModel {
  engine: 'Postgres';
}

/** HTTP/REST API 独立表单视图模型（独占同步前认证、默认认证头与默认自定义 Header 配置） */
export interface HttpApiFormModel extends BaseEngineFormModel {
  engine: 'HttpApi';
  httpApi: {
    baseUrl: string;
    defaultHeaders: Record<string, string>;
    defaultQueryParameters: Record<string, string>;
    requestTimeoutSeconds: number;
    followRedirects: boolean;
    preSyncAuth: {
      mode: HttpApiAuthMode;
      authUrl: string;
      httpMethod: 'GET' | 'POST';
      contentType: string;
      headers: Record<string, string>;
      bodyTemplate: string;
      tokenJsonPath: string;
      extractFields: Record<string, string>;
      injectLocation: HttpApiAuthInjectLocation;
      injectName: string;
      injectValueTemplate: string;
      expiresInJsonPath: string;
      defaultCacheSeconds: number;
    };
  };
}

/** 多引擎可辨识联合表单视图模型 */
export type EngineFormModel =
  | SqlServerFormModel
  | MySqlFormModel
  | DorisFormModel
  | OracleFormModel
  | PostgresFormModel
  | HttpApiFormModel;

/** 下拉 AutoComplete 检索选项（支持别名如 mssql / pg / pgsql / apache 快速过滤） */
export interface EngineSelectOption extends SelectOption {
  label: string;
  value: DbEngine;
  defaultPort: number;
  searchTokens: string;
}

const ENGINE_SEARCH_ALIASES: Record<DbEngine, string> = {
  SqlServer: 'sqlserver sql server mssql ts-sql 微软 1433',
  MySql: 'mysql mariadb rds 3306',
  Doris: 'doris apache doris starrocks olap streamload 9030 8030',
  Oracle: 'oracle oci orcl sid pdb 甲骨文 1521',
  Postgres: 'postgres postgresql pg pgsql npgsql 大象 5432',
  HttpApi: 'http https api rest json openapi 接口 443',
};

export const ENGINE_SELECT_OPTIONS: EngineSelectOption[] = DB_ENGINES.map((engine) => ({
  label: ENGINE_META[engine].displayName,
  value: engine,
  defaultPort: ENGINE_META[engine].defaultPort,
  searchTokens: `${engine} ${ENGINE_META[engine].displayName} ${ENGINE_META[engine].shortName} ${ENGINE_SEARCH_ALIASES[engine]}`.toLowerCase(),
}));

/** 下拉框 AutoComplete 自定义过滤函数 */
export function filterEngineOption(pattern: string, option: object): boolean {
  const kw = pattern.trim().toLowerCase();
  if (!kw) return true;
  const typed = option as Partial<EngineSelectOption>;
  return Boolean(typed.searchTokens?.includes(kw) || typed.label?.toLowerCase().includes(kw));
}

function createBaseFields(defaultEnvKey: string | null): BaseEngineFormModel {
  return {
    name: '',
    environmentKey: defaultEnvKey,
    shareScope: 'Private',
    host: '',
    port: 0,
    databaseName: '',
    defaultSchema: '',
    username: '',
    password: '',
    connectTimeoutSeconds: 15,
    commandTimeoutSeconds: null,
    batchSizeOverride: null,
    useSsl: false,
    trustServerCertificate: true,
    extraSafeParameters: {},
  };
}

function createDefaultDorisConfig(): DorisFormModel['doris'] {
  return {
    feHttpPort: 8030,
    beHttpPort: 8040,
    beHostMap: {},
    twoPhaseCommit: false,
    streamLoadTimeoutSeconds: 600,
    maxFilterRatio: 0,
    probeConnectTimeoutMilliseconds: 1500,
  };
}

/**
 * 工厂函数：为指定数据库引擎创建全新、完全独立的视图模型实例。
 * 每次新建或切换引擎均调用此工厂，彻底杜绝多引擎共享同一份表单状态对象。
 */

function createDefaultHttpApiConfig(): HttpApiFormModel['httpApi'] {
  return {
    baseUrl: '',
    defaultHeaders: {},
    defaultQueryParameters: {},
    requestTimeoutSeconds: 60,
    followRedirects: false,
    preSyncAuth: {
      mode: 'None',
      authUrl: '',
      httpMethod: 'POST',
      contentType: 'application/json',
      headers: {},
      bodyTemplate: '',
      tokenJsonPath: 'data.access_token',
      extractFields: {},
      injectLocation: 'Header',
      injectName: 'Authorization',
      injectValueTemplate: 'Bearer ${auth.token}',
      expiresInJsonPath: '',
      defaultCacheSeconds: 0,
    },
  };
}

export function createEngineFormModel(engine: DbEngine, defaultEnvKey: string | null): EngineFormModel {
  const base = createBaseFields(defaultEnvKey);
  switch (engine) {
    case 'MySql':
      return { ...base, engine: 'MySql', trustedForLocalInfile: false };
    case 'Doris':
      return { ...base, engine: 'Doris', doris: createDefaultDorisConfig() };
    case 'Oracle':
      return { ...base, engine: 'Oracle' };
    case 'Postgres':
      return { ...base, engine: 'Postgres' };
    case 'HttpApi':
      return { ...base, engine: 'HttpApi', useSsl: true, httpApi: createDefaultHttpApiConfig() };
    case 'SqlServer':
    default:
      return { ...base, engine: 'SqlServer' };
  }
}

/**
 * 编辑态水合函数：根据后端详情响应构造该引擎专属的全新视图模型实例。
 * 严格遵循 AGENTS.md §3.2：密码字段永远初始化为空串，绝不回填掩码 "******"。
 */
export function hydrateEngineFormModel(detail: DataSourceResponse): EngineFormModel {
  const engine: DbEngine = detail.engine ?? 'SqlServer';
  const base: BaseEngineFormModel = {
    name: detail.name ?? '',
    environmentKey: detail.environmentKey ?? null,
    shareScope: detail.shareScope ?? 'Private',
    host: detail.host ?? '',
    port: detail.port ?? 0,
    databaseName: detail.databaseName ?? '',
    defaultSchema: detail.defaultSchema ?? '',
    username: detail.username ?? '',
    password: '',
    connectTimeoutSeconds: detail.options?.connectTimeoutSeconds ?? 15,
    commandTimeoutSeconds: detail.options?.commandTimeoutSeconds ?? null,
    batchSizeOverride: detail.options?.batchSizeOverride ?? null,
    useSsl: detail.options?.useSsl === true,
    trustServerCertificate: detail.options?.trustServerCertificate !== false,
    extraSafeParameters: { ...(detail.options?.extraSafeParameters ?? {}) },
  };

  switch (engine) {
    case 'MySql':
      return {
        ...base,
        engine: 'MySql',
        trustedForLocalInfile: detail.options?.trustedForLocalInfile === true,
      };
    case 'Doris': {
      const defaults = createDefaultDorisConfig();
      const src = detail.options?.doris;
      return {
        ...base,
        engine: 'Doris',
        doris: {
          feHttpPort: src?.feHttpPort ?? defaults.feHttpPort,
          beHttpPort: src?.beHttpPort ?? defaults.beHttpPort,
          twoPhaseCommit: src?.twoPhaseCommit === true,
          streamLoadTimeoutSeconds: src?.streamLoadTimeoutSeconds ?? defaults.streamLoadTimeoutSeconds,
          maxFilterRatio: src?.maxFilterRatio ?? defaults.maxFilterRatio,
          probeConnectTimeoutMilliseconds: src?.probeConnectTimeoutMilliseconds ?? defaults.probeConnectTimeoutMilliseconds,
          beHostMap: { ...(src?.beHostMap ?? {}) },
        },
      };
    }
    case 'Oracle':
      return { ...base, engine: 'Oracle' };
    case 'Postgres':
      return { ...base, engine: 'Postgres' };
    case 'HttpApi': {
      const defaults = createDefaultHttpApiConfig();
      const src = detail.options?.httpApi;
      const srcAuth = src?.preSyncAuth;
      return {
        ...base,
        engine: 'HttpApi',
        httpApi: {
          baseUrl: src?.baseUrl ?? detail.host ?? '',
          defaultHeaders: { ...(src?.defaultHeaders ?? {}) },
          defaultQueryParameters: { ...(src?.defaultQueryParameters ?? {}) },
          requestTimeoutSeconds: src?.requestTimeoutSeconds ?? defaults.requestTimeoutSeconds,
          followRedirects: src?.followRedirects === true,
          preSyncAuth: {
            mode: srcAuth?.mode ?? defaults.preSyncAuth.mode,
            authUrl: srcAuth?.authUrl ?? '',
            httpMethod: (srcAuth?.httpMethod?.toUpperCase() === 'GET' ? 'GET' : 'POST'),
            contentType: srcAuth?.contentType ?? defaults.preSyncAuth.contentType,
            headers: { ...(srcAuth?.headers ?? {}) },
            bodyTemplate: srcAuth?.bodyTemplate ?? '',
            tokenJsonPath: srcAuth?.tokenJsonPath ?? '',
            extractFields: { ...(srcAuth?.extractFields ?? {}) },
            injectLocation: srcAuth?.injectLocation ?? defaults.preSyncAuth.injectLocation,
            injectName: srcAuth?.injectName ?? defaults.preSyncAuth.injectName,
            injectValueTemplate: srcAuth?.injectValueTemplate ?? defaults.preSyncAuth.injectValueTemplate,
            expiresInJsonPath: srcAuth?.expiresInJsonPath ?? '',
            defaultCacheSeconds: srcAuth?.defaultCacheSeconds ?? 0,
          },
        },
      };
    }
    case 'SqlServer':
    default:
      return { ...base, engine: 'SqlServer' };
  }
}

/** 校验当前引擎表单模型，返回首条中文错误信息或 null */
export function validateEngineFormModel(model: EngineFormModel, driverHasErrors: boolean): string | null {
  const meta = ENGINE_META[model.engine];
  if (!model.name.trim()) return '请输入数据源名称';
  if (model.engine === 'HttpApi') {
    const baseUrl = (model.httpApi.baseUrl || model.host).trim();
    if (!baseUrl) return '请输入 HTTP API 基础 URL';
    if (model.httpApi.preSyncAuth.mode === 'PreSyncEndpoint' && !model.httpApi.preSyncAuth.authUrl.trim()) {
      return '同步前认证接口模式必须填写认证接口 URL';
    }
    if (driverHasErrors) return 'HTTP API 请求头或参数存在不合规字符';
    return null;
  }
  if (!model.host.trim()) return '请输入主机地址';
  const hostErr = validateEndpointFieldValue(model.host, { isHost: true });
  if (hostErr) return `主机地址无效：${hostErr}`;
  if (model.port < 0 || model.port > 65535) return '端口必须为 0（引擎默认）或 1~65535';
  if (!model.databaseName.trim()) return `请输入${meta.databaseLabel}`;
  const dbErr = validateEndpointFieldValue(model.databaseName, { isOracleDatabase: model.engine === 'Oracle' });
  if (dbErr) return `${meta.databaseLabel}无效：${dbErr}`;
  const schemaErr = validateEndpointFieldValue(model.defaultSchema);
  if (schemaErr) return `默认 Schema 无效：${schemaErr}`;
  if (!model.username.trim()) return '请输入用户名';
  const userErr = validateEndpointFieldValue(model.username);
  if (userErr) return `用户名无效：${userErr}`;
  if (driverHasErrors) return '驱动高级参数存在不合规或被安全策略拦截的配置项';
  return null;
}

function buildConnectionCorePayload(model: EngineFormModel) {
  return {
    name: model.name.trim(),
    engine: model.engine,
    environmentKey: model.environmentKey?.trim() || null,
    host: model.host.trim(),
    port: model.port ?? 0,
    databaseName: model.databaseName.trim(),
    defaultSchema: model.defaultSchema.trim() || null,
    username: model.username.trim(),
    // 密码留空时显式传 null，通知后端保留原 EncryptedPassword 不变。
    password: model.password.length > 0 ? model.password : null,
    options: {
      connectTimeoutSeconds: model.connectTimeoutSeconds ?? 15,
      commandTimeoutSeconds: model.commandTimeoutSeconds ?? null,
      batchSizeOverride: model.batchSizeOverride ?? null,
      useSsl: model.useSsl === true,
      trustServerCertificate: model.trustServerCertificate !== false,
      trustedForLocalInfile: model.engine === 'MySql' ? model.trustedForLocalInfile === true : false,
      extraSafeParameters: { ...model.extraSafeParameters },
      doris: model.engine === 'Doris'
        ? { ...model.doris, beHostMap: { ...model.doris.beHostMap } }
        : null,
      httpApi: model.engine === 'HttpApi'
        ? {
            baseUrl: (model.httpApi.baseUrl || model.host).trim() || null,
            defaultHeaders: { ...model.httpApi.defaultHeaders },
            defaultQueryParameters: { ...model.httpApi.defaultQueryParameters },
            requestTimeoutSeconds: model.httpApi.requestTimeoutSeconds || 60,
            followRedirects: model.httpApi.followRedirects === true,
            preSyncAuth: {
              mode: model.httpApi.preSyncAuth.mode,
              authUrl: model.httpApi.preSyncAuth.authUrl.trim() || null,
              httpMethod: model.httpApi.preSyncAuth.httpMethod,
              contentType: model.httpApi.preSyncAuth.contentType,
              headers: { ...model.httpApi.preSyncAuth.headers },
              bodyTemplate: model.httpApi.preSyncAuth.bodyTemplate || null,
              tokenJsonPath: model.httpApi.preSyncAuth.tokenJsonPath.trim() || null,
              extractFields: { ...model.httpApi.preSyncAuth.extractFields },
              injectLocation: model.httpApi.preSyncAuth.injectLocation,
              injectName: model.httpApi.preSyncAuth.injectName.trim() || 'Authorization',
              injectValueTemplate: model.httpApi.preSyncAuth.injectValueTemplate || 'Bearer ${auth.token}',
              expiresInJsonPath: model.httpApi.preSyncAuth.expiresInJsonPath.trim() || null,
              defaultCacheSeconds: model.httpApi.preSyncAuth.defaultCacheSeconds || 0,
            },
          }
        : null,
    },
  };
}

/** 将独立引擎视图模型序列化为后端 UpsertDataSourceRequest（仅 Admin 提交 shareScope，深拷贝防止外部共享引用） */
export function buildUpsertDataSourcePayload(
  model: EngineFormModel,
  includeShareScope = false,
): UpsertDataSourceRequest {
  const core = buildConnectionCorePayload(model);
  return includeShareScope
    ? { ...core, shareScope: model.shareScope }
    : { ...core, shareScope: null };
}

/**
 * 构造保存前临时测通请求载荷（BUG-FE-01）：
 * 编辑态且密码框留空时自动附带 existingDataSourceId，通知后端复用库中加密凭据并执行安全门控；
 * 若用户已输入新密码，则不附带 existingDataSourceId，直接使用新密码测试连接。
 */
export function buildTestAdHocDataSourcePayload(
  model: EngineFormModel,
  existingDataSourceId?: string | null,
): TestAdHocDataSourceRequest {
  return {
    ...buildConnectionCorePayload(model),
    existingDataSourceId: model.password.length === 0 && existingDataSourceId ? existingDataSourceId : null,
  };
}

/** 构造服务端数据库名探查请求（允许 databaseName 为空，编辑态留空密码时附带 existingDataSourceId 复用原密文） */
export function buildDiscoverDatabasesPayload(
  model: EngineFormModel,
  existingDataSourceId?: string | null,
): DiscoverDatabasesRequest {
  return {
    ...buildConnectionCorePayload(model),
    existingDataSourceId: model.password.length === 0 && existingDataSourceId ? existingDataSourceId : null,
  };
}
