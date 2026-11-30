import type {
  CanonicalDataType,
  HighPrecisionNumericPolicy,
  OracleEmptyStringPolicy,
  SchemaDiffType,
  SchemaSyncPolicy,
  SyncMode,
  SyncRunStatus,
  SyncSourceKind,
} from '@/api/types';

export type NaiveTagType = 'default' | 'info' | 'success' | 'warning' | 'error';

/** 同步模式统一中文元信息（严禁跨页混用英文缩写） */
export const SYNC_MODE_META: Record<
  SyncMode,
  { label: string; description: string; tagType: NaiveTagType }
> = {
  FullOverwrite: {
    label: '全量覆盖',
    description: '写入影子临时表后原子置换目标表，中途失败不损毁生产数据',
    tagType: 'info',
  },
  IncrementalAppend: {
    label: '增量追加',
    description: '按水位线列单调拉取并追加写入，必须指定水位线列',
    tagType: 'warning',
  },
  IncrementalUpsert: {
    label: '增量合并',
    description: '按主键或逻辑键幂等合并更新，支持配合水位线列增量同步',
    tagType: 'success',
  },
};

export const SYNC_MODE_OPTIONS: ReadonlyArray<{ label: string; value: SyncMode }> = [
  { label: SYNC_MODE_META.FullOverwrite.label, value: 'FullOverwrite' },
  { label: SYNC_MODE_META.IncrementalAppend.label, value: 'IncrementalAppend' },
  { label: SYNC_MODE_META.IncrementalUpsert.label, value: 'IncrementalUpsert' },
];

/** 同步源端类型选项（表同步 / 自定义只读 SQL 查询） */
export const SYNC_SOURCE_KIND_OPTIONS: ReadonlyArray<{ label: string; value: SyncSourceKind }> = [
  { label: '数据表', value: 'Table' },
  { label: '自定义 SQL 查询', value: 'CustomSql' },
  { label: 'HTTP API 接口', value: 'HttpApi' },
];

/** 自定义 SQL 查询语句最大字符长度上限（与后端只读 SQL 卫士保持一致） */
export const MAX_CUSTOM_QUERY_SQL_LENGTH = 16_384;

/** 6 种运行状态统一语义元信息 */
export const RUN_STATUS_META: Record<
  SyncRunStatus,
  { label: string; tagType: NaiveTagType; isActive: boolean; isTerminal: boolean }
> = {
  Queued: { label: '排队中', tagType: 'default', isActive: true, isTerminal: false },
  Running: { label: '运行中', tagType: 'info', isActive: true, isTerminal: false },
  Succeeded: { label: '已成功', tagType: 'success', isActive: false, isTerminal: true },
  PartiallyFailed: { label: '部分失败', tagType: 'warning', isActive: false, isTerminal: true },
  Failed: { label: '已失败', tagType: 'error', isActive: false, isTerminal: true },
  Cancelled: { label: '已取消', tagType: 'default', isActive: false, isTerminal: true },
};

export const RUN_STATUS_OPTIONS: ReadonlyArray<{ label: string; value: SyncRunStatus }> = [
  { label: RUN_STATUS_META.Queued.label, value: 'Queued' },
  { label: RUN_STATUS_META.Running.label, value: 'Running' },
  { label: RUN_STATUS_META.Succeeded.label, value: 'Succeeded' },
  { label: RUN_STATUS_META.PartiallyFailed.label, value: 'PartiallyFailed' },
  { label: RUN_STATUS_META.Failed.label, value: 'Failed' },
  { label: RUN_STATUS_META.Cancelled.label, value: 'Cancelled' },
];

/** 判断运行状态是否仍处于活跃态（需开启 2s 轮询与允许取消） */
export function isActiveRunStatus(status?: SyncRunStatus | null): boolean {
  return status === 'Queued' || status === 'Running';
}

/** 判断运行状态是否已进入终态（必须立即停轮询、隐藏取消按钮） */
export function isTerminalRunStatus(status?: SyncRunStatus | null): boolean {
  return Boolean(status) && !isActiveRunStatus(status);
}

/** 表结构同步策略中文选项 */
export const SCHEMA_SYNC_POLICY_OPTIONS: ReadonlyArray<{
  label: string;
  value: SchemaSyncPolicy;
  description: string;
}> = [
  {
    label: '自动安全演进 (AutoSyncSafeAdditive)',
    value: 'AutoSyncSafeAdditive',
    description: '缺失时自动建表；已有表仅自动执行新增列、安全扩宽等非破坏性变更',
  },
  {
    label: '仅缺失时建表 (CreateIfMissing)',
    value: 'CreateIfMissing',
    description: '目标表不存在时自动建表；目标表已存在时跳过自动 ALTER',
  },
  {
    label: '要求目标表已存在 (RequireExisting)',
    value: 'RequireExisting',
    description: '禁止自动建表或改表，目标表缺失或结构不兼容时阻断执行',
  },
];

/** 表结构差异类型中文标签 */
export const SCHEMA_DIFF_TYPE_LABELS: Record<SchemaDiffType, string> = {
  CreateTable: '新建目标表',
  AddColumn: '安全新增列',
  WidenColumn: '安全扩宽列',
  RelaxNullability: '放宽可空约束',
  AdjustIdentityMode: '调整自增模式',
  DropColumn: '目标多余列（阻断）',
  TypeNarrowingOrMismatch: '类型缩窄/不兼容（阻断）',
  PrimaryKeyMismatch: '主键结构不一致（阻断）',
  KeyColumnAlteration: '键列不可在线变更（阻断）',
};

/** 标准中间数据类型列表（用于列映射目标类型覆盖下拉） */
export const CANONICAL_DATA_TYPES: readonly CanonicalDataType[] = [
  'Boolean',
  'Int16',
  'Int32',
  'Int64',
  'Int128',
  'Float',
  'Double',
  'Decimal',
  'String',
  'Bytes',
  'DateOnly',
  'TimeOnly',
  'DateTimeUnspecified',
  'DateTimeUtc',
  'Guid',
  'Json',
] as const;

/** Oracle 空字符串归一化策略选项 */
export const ORACLE_EMPTY_STRING_POLICY_OPTIONS: ReadonlyArray<{
  label: string;
  value: OracleEmptyStringPolicy;
}> = [
  { label: '放宽目标列可空 (RelaxColumnNullability)', value: 'RelaxColumnNullability' },
  { label: '替换为单空格 (ReplaceWithSingleSpace)', value: 'ReplaceWithSingleSpace' },
  { label: '遇空串直接报错 (FailOnEmpty)', value: 'FailOnEmpty' },
];

/** 超过 28 位高精度数值处理策略选项 */
export const HIGH_PRECISION_NUMERIC_POLICY_OPTIONS: ReadonlyArray<{
  label: string;
  value: HighPrecisionNumericPolicy;
}> = [
  { label: '透传文本或合理舍入 (PassThroughAsStringOrRound)', value: 'PassThroughAsStringOrRound' },
  { label: '舍入至 Decimal(28) (RoundToDecimal28)', value: 'RoundToDecimal28' },
  { label: '溢出即失败 (FailOnOverflow)', value: 'FailOnOverflow' },
];

/** 流式批次行数快捷预设与默认单批内存上限（32 MiB） */
export const BATCH_SIZE_PRESETS = [1000, 2000, 5000, 10000] as const;
export const DEFAULT_BATCH_SIZE = 2000;
export const DEFAULT_MAX_BATCH_BYTES = 33_554_432;

/** Cron 常用调度预设芯片 */
export const CRON_PRESETS: ReadonlyArray<{ label: string; value: string }> = [
  { label: '每 5 分钟', value: '*/5 * * * *' },
  { label: '每小时整点', value: '0 * * * *' },
  { label: '每日 02:00', value: '0 2 * * *' },
];

/** 常用调度时区选项 */
export const TIMEZONE_OPTIONS: ReadonlyArray<{ label: string; value: string }> = [
  { label: 'UTC (协调世界时)', value: 'UTC' },
  { label: 'Asia/Shanghai (北京时间 UTC+8)', value: 'Asia/Shanghai' },
  { label: 'Asia/Tokyo (东京 UTC+9)', value: 'Asia/Tokyo' },
  { label: 'America/New_York (美东)', value: 'America/New_York' },
  { label: 'Europe/London (伦敦)', value: 'Europe/London' },
];

/**
 * 获取当前 Web Client 浏览器默认 IANA 时区（如 Asia/Shanghai）：
 * 若浏览器运行时环境不支持 Intl 时区解析或返回空串，安全回退为 'UTC'。
 */
export function getClientDefaultTimeZone(): string {
  try {
    const resolved = Intl.DateTimeFormat().resolvedOptions().timeZone;
    if (typeof resolved === 'string' && resolved.trim().length > 0) {
      return resolved.trim();
    }
  } catch {
    // 某些受限运行时可能无法访问 Intl 时区数据库，回退 UTC。
  }
  return 'UTC';
}

/**
 * 基于常用时区列表构造动态调度时区下拉选项：
 * 1. 自动识别浏览器当前时区并标注「当前浏览器时区」置顶展示（若不在预设清单中则动态补入）；
 * 2. 若编辑态已有已保存时区不在清单内，同样动态补入以保证完整回显不丢失。
 */
export function buildTimeZoneOptions(
  currentTimeZone?: string | null,
): Array<{ label: string; value: string }> {
  const clientTz = getClientDefaultTimeZone();
  const seen = new Set<string>();
  const result: Array<{ label: string; value: string }> = [];

  // 1. 置顶当前浏览器时区
  const clientPreset = TIMEZONE_OPTIONS.find((item) => item.value === clientTz);
  result.push({
    label: clientPreset ? `${clientPreset.label} · 当前浏览器时区` : `${clientTz} (当前浏览器时区)`,
    value: clientTz,
  });
  seen.add(clientTz);

  // 2. 若编辑态已保存时区既非浏览器时区也不在预设清单，紧随补入确保回显可见
  const savedTz = currentTimeZone?.trim();
  if (savedTz && !seen.has(savedTz) && !TIMEZONE_OPTIONS.some((item) => item.value === savedTz)) {
    result.push({
      label: `${savedTz} (已保存时区)`,
      value: savedTz,
    });
    seen.add(savedTz);
  }

  // 3. 追加剩余预设时区
  for (const item of TIMEZONE_OPTIONS) {
    if (!seen.has(item.value)) {
      result.push({ label: item.label, value: item.value });
      seen.add(item.value);
    }
  }

  return result;
}

/**
 * 过滤条件 SQL 危险关键字黑名单（AGENTS.md §3.4）：
 * 与后端 FilterSql 守卫一致，拦截多语句分号、注释截断及任意 DDL/DML 关键字。
 */
const FORBIDDEN_FILTER_KEYWORD_REGEX =
  /\b(DROP|DELETE|UPDATE|INSERT|ALTER|TRUNCATE|CREATE|EXEC|EXECUTE|MERGE|GRANT|REVOKE|INTO|COPY|CALL)\b/i;

/**
 * 校验单表附加过滤条件 parameterizedFilterSql：
 * 合法返回 null，不合法返回面向用户的中文拦截原因。
 */
export function validateFilterSql(sql?: string | null): string | null {
  const trimmed = sql?.trim();
  if (!trimmed) {
    return null;
  }
  if (/^WHERE\b/i.test(trimmed)) {
    return '过滤条件无需包含前导 WHERE 关键字，请直接填写条件表达式（如 status = 1）';
  }
  if (trimmed.includes(';')) {
    return '过滤条件严禁包含分号 (;) 以防多语句注入';
  }
  if (trimmed.includes('--') || trimmed.includes('/*') || trimmed.includes('*/')) {
    return '过滤条件严禁包含 SQL 注释符号 (--、/*、*/)';
  }
  const keywordMatch = trimmed.match(FORBIDDEN_FILTER_KEYWORD_REGEX);
  if (keywordMatch) {
    return `过滤条件包含禁止使用的 SQL 关键字 "${keywordMatch[1]?.toUpperCase()}"`;
  }
  return null;
}

/**
 * 自定义只读 SQL 禁止出现的写/DDL/DML/外带高危关键字集合（全大写）：
 * 镜像后端只读 SQL 词法守卫，仅对单引号字符串、引号标识符与标准注释外的词元生效；
 * 注意有意放行 REPLACE 字符串函数，避免合法 SELECT REPLACE(col, 'a', 'b') 误杀（REPLACE INTO 已由首词与 INTO 双重拦截）。
 */
const FORBIDDEN_CUSTOM_SQL_KEYWORDS = new Set<string>([
  'INSERT',
  'UPDATE',
  'DELETE',
  'MERGE',
  'UPSERT',
  'CREATE',
  'ALTER',
  'DROP',
  'TRUNCATE',
  'GRANT',
  'REVOKE',
  'DENY',
  'EXEC',
  'EXECUTE',
  'CALL',
  'COPY',
  'INTO',
  'OUTFILE',
  'DUMPFILE',
  'LOAD',
  'LOAD_FILE',
  'BULK',
  'OPENROWSET',
  'OPENDATASOURCE',
  'OPENQUERY',
  'XP_CMDSHELL',
  'SP_EXECUTESQL',
  'WAITFOR',
  'SHUTDOWN',
  'RECONFIGURE',
  'BACKUP',
  'RESTORE',
  'ATTACH',
  'DETACH',
  'PRAGMA',
  'LOCK',
  'UTL_HTTP',
  'UTL_FILE',
  'UTL_INADDR',
  'UTL_TCP',
  'DBMS_LDAP',
  'DBMS_SCHEDULER',
  'DBMS_SQL',
  'PG_READ_FILE',
  'PG_READ_BINARY_FILE',
  'PG_LS_DIR',
  'PG_EXECUTE_SERVER_PROGRAM',
  'LO_IMPORT',
  'LO_EXPORT',
  'DBLINK',
  'DBLINK_EXEC',
]);

function isWordStart(ch: string): boolean {
  const code = ch.charCodeAt(0);
  return (code >= 65 && code <= 90) || (code >= 97 && code <= 122) || code === 95;
}

function isWordPart(ch: string): boolean {
  const code = ch.charCodeAt(0);
  return (
    isWordStart(ch) ||
    (code >= 48 && code <= 57) ||
    code === 36
  );
}

/**
 * 扫描并跳过成对引号/方括号包裹的字面量或标识符（支持双写转义），未闭合返回 -1。
 */
function scanDelimitedSegment(sql: string, start: number, closeChar: string): number {
  let i = start + 1;
  while (i < sql.length) {
    if (sql[i] === closeChar) {
      if (sql[i + 1] === closeChar) {
        i += 2;
        continue;
      }
      return i + 1;
    }
    i += 1;
  }
  return -1;
}

/**
 * 前端只读自定义 SQL 词法预检（镜像后端安全守卫）：
 * 校验非空、长度上限、首个有效关键字为 SELECT/WITH、禁止分号与多语句、
 * 禁止未闭合引号/注释与 # / /*! 注释、拦截写/DDL/DML/外带高危关键字，并校验括号平衡。
 * 合法返回 null，不合法返回面向用户的中文原因。
 */
export function validateCustomQuerySql(sql?: string | null): string | null {
  const trimmed = sql?.trim() ?? '';
  if (!trimmed) {
    return '请填写自定义 SQL 查询语句';
  }
  if (trimmed.includes('\0')) {
    return '自定义 SQL 禁止包含空字符 (NUL)';
  }
  if (trimmed.length > MAX_CUSTOM_QUERY_SQL_LENGTH) {
    return `自定义 SQL 长度不能超过 ${MAX_CUSTOM_QUERY_SQL_LENGTH} 个字符（当前 ${trimmed.length} 字符）`;
  }

  let firstEffectiveToken: string | null = null;
  let parenDepth = 0;
  let i = 0;

  while (i < trimmed.length) {
    const ch = trimmed[i]!;
    const next = trimmed[i + 1];

    // 跳过空白字符
    if (/\s/.test(ch)) {
      i += 1;
      continue;
    }

    // 跳过标准单行注释 (-- ... \n)
    if (ch === '-' && next === '-') {
      i += 2;
      while (i < trimmed.length && trimmed[i] !== '\n') {
        i += 1;
      }
      continue;
    }

    // 拦截 MySQL 井号注释 (#)
    if (ch === '#') {
      return '自定义 SQL 禁止包含 # 注释或指令';
    }

    // 处理块注释 (/* ... */)，同时拦截 MySQL 条件注释 (/*! ... */)
    if (ch === '/' && next === '*') {
      if (trimmed[i + 2] === '!') {
        return '自定义 SQL 禁止包含 MySQL 条件执行注释 (/*! ... */)';
      }
      const closeIdx = trimmed.indexOf('*/', i + 2);
      if (closeIdx < 0) {
        return '自定义 SQL 存在未闭合的块注释 (/* ... */)';
      }
      i = closeIdx + 2;
      continue;
    }

    // 拦截孤立的块注释闭合符 (*/)
    if (ch === '*' && next === '/') {
      return '自定义 SQL 存在多余的块注释闭合符 (*/)';
    }

    // 单引号字符串字面量：内部词元、分号与括号均忽略，但必须严格闭合
    if (ch === "'") {
      if (firstEffectiveToken === null) {
        firstEffectiveToken = "'";
      }
      const end = scanDelimitedSegment(trimmed, i, "'");
      if (end < 0) {
        return '自定义 SQL 存在未闭合的单引号字符串';
      }
      i = end;
      continue;
    }

    // 双引号标识符（PostgreSQL / Oracle）
    if (ch === '"') {
      if (firstEffectiveToken === null) {
        firstEffectiveToken = '"';
      }
      const end = scanDelimitedSegment(trimmed, i, '"');
      if (end < 0) {
        return '自定义 SQL 存在未闭合的双引号标识符';
      }
      i = end;
      continue;
    }

    // 反引号标识符（MySQL / Doris）
    if (ch === '`') {
      if (firstEffectiveToken === null) {
        firstEffectiveToken = '`';
      }
      const end = scanDelimitedSegment(trimmed, i, '`');
      if (end < 0) {
        return '自定义 SQL 存在未闭合的反引号标识符';
      }
      i = end;
      continue;
    }

    // 方括号标识符（SQL Server）
    if (ch === '[') {
      if (firstEffectiveToken === null) {
        firstEffectiveToken = '[';
      }
      const end = scanDelimitedSegment(trimmed, i, ']');
      if (end < 0) {
        return '自定义 SQL 存在未闭合的方括号标识符 ([...])';
      }
      i = end;
      continue;
    }

    // 禁止任何非字符串/非注释内的分号（防多语句与子查询包裹破坏）
    if (ch === ';') {
      return '自定义 SQL 禁止包含分号 (;)，请移除末尾分号且勿编写多条语句';
    }

    // 括号平衡校验
    if (ch === '(') {
      if (firstEffectiveToken === null) {
        firstEffectiveToken = '(';
      }
      parenDepth += 1;
      i += 1;
      continue;
    }
    if (ch === ')') {
      if (firstEffectiveToken === null) {
        firstEffectiveToken = ')';
      }
      parenDepth -= 1;
      if (parenDepth < 0) {
        return '自定义 SQL 存在多余的右括号 )，请检查括号匹配';
      }
      i += 1;
      continue;
    }

    // 词元扫描：识别首个有效关键字并拦截写/DDL/DML/外带高危关键字
    if (isWordStart(ch)) {
      let end = i + 1;
      while (end < trimmed.length && isWordPart(trimmed[end]!)) {
        end += 1;
      }
      const word = trimmed.slice(i, end).toUpperCase();
      if (firstEffectiveToken === null) {
        firstEffectiveToken = word;
        if (word !== 'SELECT' && word !== 'WITH') {
          return '自定义 SQL 必须以只读 SELECT 或 WITH 关键字开头';
        }
      } else if (FORBIDDEN_CUSTOM_SQL_KEYWORDS.has(word)) {
        return `自定义 SQL 包含禁止使用的关键字 "${word}"（仅允许只读查询）`;
      }
      i = end;
      continue;
    }

    if (firstEffectiveToken === null) {
      firstEffectiveToken = ch;
    }
    i += 1;
  }

  if (firstEffectiveToken !== 'SELECT' && firstEffectiveToken !== 'WITH') {
    return '自定义 SQL 必须以只读 SELECT 或 WITH 关键字开头';
  }
  if (parenDepth > 0) {
    return '自定义 SQL 存在未闭合的左括号 (，请检查括号匹配';
  }
  return null;
}
