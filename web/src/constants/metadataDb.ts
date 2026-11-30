import type { MetadataDatabaseSetupRequest, MetadataDbProvider } from '@/api/types';
import { validateEndpointFieldValue } from './engines';

/** 默认内置 SQLite 元数据库文件路径 */
export const DEFAULT_SQLITE_FILE_PATH = 'App_Data/synchronizer.db';

/** 支持的 5 种平台元数据库固定展示顺序 */
export const DEFAULT_METADATA_PROVIDERS: readonly MetadataDbProvider[] = [
  'Sqlite',
  'Postgres',
  'MySql',
  'SqlServer',
  'Oracle',
] as const;

/** 单个平台元数据库引擎的前端展示与默认参数元信息 */
export interface MetadataDbProviderMeta {
  provider: MetadataDbProvider;
  displayName: string;
  shortName: string;
  subtitle: string;
  defaultPort: number | null;
  databaseLabel: string;
  databasePlaceholder: string;
  hostPlaceholder: string;
  usernamePlaceholder: string;
  fgVar: string;
  bgVar: string;
  borderVar: string;
}

/** 5 种平台元数据库元信息映射 */
export const METADATA_DB_META: Record<MetadataDbProvider, MetadataDbProviderMeta> = {
  Sqlite: {
    provider: 'Sqlite',
    displayName: 'SQLite',
    shortName: 'SQLite',
    subtitle: '默认内置 · 免部署',
    defaultPort: null,
    databaseLabel: '数据文件路径',
    databasePlaceholder: DEFAULT_SQLITE_FILE_PATH,
    hostPlaceholder: '',
    usernamePlaceholder: '',
    fgVar: 'var(--engine-sqlite-fg)',
    bgVar: 'var(--engine-sqlite-bg)',
    borderVar: 'var(--engine-sqlite-border)',
  },
  Postgres: {
    provider: 'Postgres',
    displayName: 'PostgreSQL',
    shortName: 'PostgreSQL',
    subtitle: '默认端口 5432',
    defaultPort: 5432,
    databaseLabel: '数据库名',
    databasePlaceholder: '例如：etlkit_meta',
    hostPlaceholder: '例如：127.0.0.1 或 pg.internal',
    usernamePlaceholder: '例如：postgres',
    fgVar: 'var(--engine-postgres-fg)',
    bgVar: 'var(--engine-postgres-bg)',
    borderVar: 'var(--engine-postgres-border)',
  },
  MySql: {
    provider: 'MySql',
    displayName: 'MySQL',
    shortName: 'MySQL',
    subtitle: '默认端口 3306',
    defaultPort: 3306,
    databaseLabel: '数据库名',
    databasePlaceholder: '例如：etlkit_meta',
    hostPlaceholder: '例如：127.0.0.1 或 mysql.internal',
    usernamePlaceholder: '例如：root',
    fgVar: 'var(--engine-mysql-fg)',
    bgVar: 'var(--engine-mysql-bg)',
    borderVar: 'var(--engine-mysql-border)',
  },
  SqlServer: {
    provider: 'SqlServer',
    displayName: 'SQL Server',
    shortName: 'SQL Server',
    subtitle: '默认端口 1433',
    defaultPort: 1433,
    databaseLabel: '数据库名',
    databasePlaceholder: '例如：EtlKitMeta',
    hostPlaceholder: '例如：127.0.0.1 或 sql.internal',
    usernamePlaceholder: '例如：sa',
    fgVar: 'var(--engine-sqlserver-fg)',
    bgVar: 'var(--engine-sqlserver-bg)',
    borderVar: 'var(--engine-sqlserver-border)',
  },
  Oracle: {
    provider: 'Oracle',
    displayName: 'Oracle',
    shortName: 'Oracle',
    subtitle: '默认端口 1521',
    defaultPort: 1521,
    databaseLabel: '服务名 / PDB',
    databasePlaceholder: '例如：ORCLPDB1 或 FREEPDB1',
    hostPlaceholder: '例如：127.0.0.1 或 oracle.internal',
    usernamePlaceholder: '例如：ETLKIT_META',
    fgVar: 'var(--engine-oracle-fg)',
    bgVar: 'var(--engine-oracle-bg)',
    borderVar: 'var(--engine-oracle-border)',
  },
};

/** 首次安装向导 Step 1 的结构化表单模型（严禁接收原始连接字符串） */
export interface MetadataDbFormState {
  provider: MetadataDbProvider;
  sqliteFilePath: string;
  host: string;
  port: number | null;
  databaseName: string;
  username: string;
  password: string;
  useSsl: boolean;
  trustServerCertificate: boolean;
}

/** 创建默认平台元数据库表单模型 */
export function createDefaultMetadataDbForm(
  provider: MetadataDbProvider = 'Sqlite',
): MetadataDbFormState {
  const meta = METADATA_DB_META[provider] ?? METADATA_DB_META.Sqlite;
  return {
    provider: meta.provider,
    sqliteFilePath: DEFAULT_SQLITE_FILE_PATH,
    host: '',
    port: meta.defaultPort,
    databaseName: '',
    username: '',
    password: '',
    useSsl: false,
    trustServerCertificate: true,
  };
}

/** 获取平台元数据库展示名 */
export function getMetadataProviderLabel(provider?: MetadataDbProvider | null): string {
  if (!provider) {
    return METADATA_DB_META.Sqlite.displayName;
  }
  return METADATA_DB_META[provider]?.displayName ?? provider;
}

/** 校验元数据库表单结构化字段（返回中文错误文案，null 表示通过） */
export function validateMetadataDbForm(form: MetadataDbFormState): string | null {
  if (form.provider === 'Sqlite') {
    const filePath = form.sqliteFilePath.trim();
    if (!filePath) {
      return '请输入 SQLite 数据库文件路径';
    }
    if (/[;\0\r\n]/.test(filePath)) {
      return 'SQLite 文件路径禁止包含分号 (;) 或换行控制字符';
    }
    return null;
  }

  const host = form.host.trim();
  if (!host) {
    return '请输入数据库主机地址';
  }
  const hostErr = validateEndpointFieldValue(host, { isHost: true });
  if (hostErr) {
    return `主机地址${hostErr}`;
  }

  if (
    form.port === null ||
    !Number.isInteger(form.port) ||
    form.port < 1 ||
    form.port > 65535
  ) {
    return '请输入有效的端口号（1 ~ 65535）';
  }

  const meta = METADATA_DB_META[form.provider];
  const dbName = form.databaseName.trim();
  if (!dbName) {
    return `请输入${meta.databaseLabel}`;
  }
  const dbErr = validateEndpointFieldValue(dbName, {
    isOracleDatabase: form.provider === 'Oracle',
  });
  if (dbErr) {
    return `${meta.databaseLabel}${dbErr}`;
  }

  const username = form.username.trim();
  if (!username) {
    return '请输入数据库用户名';
  }
  const userErr = validateEndpointFieldValue(username);
  if (userErr) {
    return `用户名${userErr}`;
  }

  return null;
}

/** 将表单模型序列化为后端强类型 MetadataDatabaseSetupRequest */
export function buildMetadataDatabaseRequest(
  form: MetadataDbFormState,
): MetadataDatabaseSetupRequest {
  if (form.provider === 'Sqlite') {
    return {
      provider: 'Sqlite',
      sqliteFilePath: form.sqliteFilePath.trim() || DEFAULT_SQLITE_FILE_PATH,
    };
  }

  const meta = METADATA_DB_META[form.provider];
  return {
    provider: form.provider,
    host: form.host.trim(),
    port: form.port ?? meta.defaultPort,
    databaseName: form.databaseName.trim(),
    username: form.username.trim(),
    password: form.password || null,
    useSsl: form.useSsl,
    trustServerCertificate: form.trustServerCertificate,
  };
}

/** 格式化目标元数据库摘要文案（用于 Step 2 摘要栏展示，绝不含密码） */
export function formatMetadataDbTargetSummary(form: MetadataDbFormState): string {
  if (form.provider === 'Sqlite') {
    return form.sqliteFilePath.trim() || DEFAULT_SQLITE_FILE_PATH;
  }
  const meta = METADATA_DB_META[form.provider];
  const host = form.host.trim() || 'localhost';
  const port = form.port ?? meta.defaultPort ?? '';
  const db = form.databaseName.trim();
  return `${host}:${port}/${db}`;
}
