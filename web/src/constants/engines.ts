import type { DbEngine } from '@/api/types';

/** 单个数据库引擎的前端展示与安全参数元数据 */
export interface DbEngineMeta {
  engine: DbEngine;
  displayName: string;
  shortName: string;
  defaultPort: number;
  defaultSchemaHint: string;
  databaseLabel: string;
  databasePlaceholder: string;
  fgVar: string;
  bgVar: string;
  borderVar: string;
  /** 允许在 extraSafeParameters 中配置的白名单键（与后端 ConnectionStringGuard 100% 同步） */
  extraParamAllowlist: readonly string[];
}

/** 支持的 5 种数据库引擎固定展示顺序 */
export const DB_ENGINES: readonly DbEngine[] = [
  'SqlServer',
  'MySql',
  'Doris',
  'Oracle',
  'Postgres',
  'HttpApi',
] as const;

const MYSQL_AND_DORIS_ALLOWLIST = [
  'CharSet',
  'CharacterSet',
  'Pooling',
  'MinimumPoolSize',
  'MaximumPoolSize',
  'ConnectionLifeTime',
  'ConnectionReset',
  'Keepalive',
  'ConvertZeroDateTime',
  'AllowZeroDateTime',
  'TreatTinyAsBoolean',
  'GuidFormat',
  'Pipelining',
  'UseCompression',
] as const;

/** 五库完整元信息映射 */
export const ENGINE_META: Record<DbEngine, DbEngineMeta> = {
  SqlServer: {
    engine: 'SqlServer',
    displayName: 'SQL Server',
    shortName: 'SQL Server',
    defaultPort: 1433,
    defaultSchemaHint: 'dbo',
    databaseLabel: '数据库名',
    databasePlaceholder: '例如：OrdersDb 或 ${ORDER_DB_NAME}',
    fgVar: 'var(--engine-sqlserver-fg)',
    bgVar: 'var(--engine-sqlserver-bg)',
    borderVar: 'var(--engine-sqlserver-border)',
    extraParamAllowlist: [
      'ApplicationIntent',
      'MultiSubnetFailover',
      'Max Pool Size',
      'Min Pool Size',
      'Pooling',
      'Packet Size',
      'Load Balance Timeout',
      'ConnectRetryCount',
      'ConnectRetryInterval',
    ],
  },
  MySql: {
    engine: 'MySql',
    displayName: 'MySQL',
    shortName: 'MySQL',
    defaultPort: 3306,
    defaultSchemaHint: '留空默认同数据库名',
    databaseLabel: '数据库名',
    databasePlaceholder: '例如：app_core 或 ${MYSQL_DB}',
    fgVar: 'var(--engine-mysql-fg)',
    bgVar: 'var(--engine-mysql-bg)',
    borderVar: 'var(--engine-mysql-border)',
    extraParamAllowlist: MYSQL_AND_DORIS_ALLOWLIST,
  },
  Doris: {
    engine: 'Doris',
    displayName: 'Apache Doris',
    shortName: 'Doris',
    defaultPort: 9030,
    defaultSchemaHint: '留空默认同数据库名',
    databaseLabel: '数据库名',
    databasePlaceholder: '例如：ods_mall 或 ${DORIS_DB}',
    fgVar: 'var(--engine-doris-fg)',
    bgVar: 'var(--engine-doris-bg)',
    borderVar: 'var(--engine-doris-border)',
    extraParamAllowlist: MYSQL_AND_DORIS_ALLOWLIST,
  },
  Oracle: {
    engine: 'Oracle',
    displayName: 'Oracle',
    shortName: 'Oracle',
    defaultPort: 1521,
    defaultSchemaHint: '留空默认大写用户名 UPPER(username)',
    databaseLabel: '服务名 (Service Name)',
    databasePlaceholder: '例如：ORCLPDB1 或 ${ORACLE_SERVICE}',
    fgVar: 'var(--engine-oracle-fg)',
    bgVar: 'var(--engine-oracle-bg)',
    borderVar: 'var(--engine-oracle-border)',
    extraParamAllowlist: [
      'Pooling',
      'Min Pool Size',
      'Max Pool Size',
      'Incr Pool Size',
      'Decr Pool Size',
      'Connection Lifetime',
      'Statement Cache Size',
      'Self Tuning',
      'Validate Connection',
      'Load Balancing',
      'HA Events',
      'Application Continuity',
    ],
  },
  Postgres: {
    engine: 'Postgres',
    displayName: 'PostgreSQL',
    shortName: 'PostgreSQL',
    defaultPort: 5432,
    defaultSchemaHint: 'public',
    databaseLabel: '数据库名',
    databasePlaceholder: '例如：analytics 或 ${PG_DB}',
    fgVar: 'var(--engine-postgres-fg)',
    bgVar: 'var(--engine-postgres-bg)',
    borderVar: 'var(--engine-postgres-border)',
    extraParamAllowlist: [
      'ApplicationName',
      'Pooling',
      'MinPoolSize',
      'MaxPoolSize',
      'ConnectionIdleLifetime',
      'ConnectionLifetime',
      'KeepAlive',
      'TcpKeepAlive',
      'Timezone',
      'SearchPath',
      'ClientEncoding',
      'IncludeErrorDetail',
      'MaxAutoPrepare',
      'AutoPrepareMinUsages',
      'ReadBufferSize',
      'WriteBufferSize',
      'NoResetOnClose',
      'ServerCompatibilityMode',
    ],
  },
  HttpApi: {
    engine: 'HttpApi',
    displayName: 'HTTP / REST API',
    shortName: 'HTTP API',
    defaultPort: 443,
    defaultSchemaHint: '无需填写 Schema',
    databaseLabel: '服务分组（可选）',
    databasePlaceholder: '例如：erp-openapi（留空默认 api）',
    fgVar: 'var(--engine-httpapi-fg)',
    bgVar: 'var(--engine-httpapi-bg)',
    borderVar: 'var(--engine-httpapi-border)',
    extraParamAllowlist: [],
  },
};

/**
 * 全局高危连接参数黑名单（归一化去空格/下划线/短横线后比对）：
 * 与后端 ConnectionStringGuard.BlockedNormalizedKeys 严格一致，前端提前拦截防宿主身份冒用与本地文件读取。
 */
export const BLOCKED_CONNECTION_KEYS: ReadonlySet<string> = new Set([
  'integratedsecurity',
  'trustedconnection',
  'attachdbfilename',
  'initialfilename',
  'userinstance',
  'contextconnection',
  'passfile',
  'sslkey',
  'sslcert',
  'sslcertificate',
  'sslpassword',
  'rootcertificate',
  'tnsadmin',
  'walletlocation',
  'walletpassword',
  'tokenlocation',
  'proxyuserid',
  'proxypassword',
  'dbaprivilege',
  'allowloadlocalinfile',
  'allowloadlocalinfileinpath',
  'serverrsapublickeyfile',
  'certificatefile',
  'certificatepassword',
]);

/** 禁止通过 extraSafeParameters 覆盖的基础寻址与凭据保留键 */
export const RESERVED_CORE_CONNECTION_KEYS: ReadonlySet<string> = new Set([
  'datasource',
  'server',
  'host',
  'addr',
  'address',
  'networkaddress',
  'port',
  'database',
  'initialcatalog',
  'userid',
  'uid',
  'user',
  'username',
  'password',
  'pwd',
  'persistsecurityinfo',
]);

/** 归一化参数键：移除空格、下划线与连字符并转小写，匹配后端黑名单比对算法 */
export function normalizeConnectionKey(key: string): string {
  return key.replace(/[\s_-]/g, '').toLowerCase();
}

/** 校验 extraSafeParameters 的单个键名是否合规（返回中文拦截原因，null 表示通过） */
export function validateExtraSafeParameterKey(engine: DbEngine, rawKey: string): string | null {
  const trimmed = rawKey.trim();
  if (!trimmed) {
    return '参数名不能为空';
  }
  const normalized = normalizeConnectionKey(trimmed);
  if (BLOCKED_CONNECTION_KEYS.has(normalized)) {
    return `高危安全参数 "${trimmed}" 被安全策略严格禁止`;
  }
  if (RESERVED_CORE_CONNECTION_KEYS.has(normalized)) {
    return `核心连接字段 "${trimmed}" 不可通过扩展参数覆盖，请在基础连接区填写`;
  }
  const allowlist = ENGINE_META[engine].extraParamAllowlist;
  const matched = allowlist.some((item) => item.toLowerCase() === trimmed.toLowerCase());
  if (!matched) {
    return `参数 "${trimmed}" 不在 ${ENGINE_META[engine].displayName} 安全白名单中`;
  }
  return null;
}

/** 校验 extraSafeParameters 值是否包含分号或控制字符 */
export function validateExtraSafeParameterValue(value: string): string | null {
  if (/[;\0\r\n]/.test(value)) {
    return '参数值禁止包含分号 (;) 或换行控制字符';
  }
  return null;
}

/**
 * 校验结构化连接字段（Host / DatabaseName / Username / DefaultSchema）：
 * 与后端 ConnectionStringGuard.ValidateEndpointFields 保持一致，防连接串注入。
 */
export function validateEndpointFieldValue(
  value: string,
  options: { isHost?: boolean; isOracleDatabase?: boolean } = {},
): string | null {
  if (!value) {
    return null;
  }
  if (/[;\0\r\n'"]/.test(value)) {
    return '禁止包含分号 (;)、引号或换行控制字符';
  }
  if (options.isHost) {
    if (/\s/.test(value)) {
      return '主机地址禁止包含空白字符';
    }
    if (/[()=]/.test(value)) {
      return '主机地址禁止包含括号或等号';
    }
  }
  if (options.isOracleDatabase && /[()=]/.test(value)) {
    return 'Oracle 服务名禁止包含括号或等号';
  }
  return null;
}
