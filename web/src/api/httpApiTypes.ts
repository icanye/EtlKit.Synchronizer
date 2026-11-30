/**
 * HTTP/REST API 数据源同步前端强类型契约（待后端启动后可执行 `npm run api:gen` 自动同步至 schema.d.ts）。
 */

export type HttpApiAuthMode = 'None' | 'Basic' | 'BearerToken' | 'ApiKey' | 'PreSyncEndpoint';
export type HttpApiAuthInjectLocation = 'Header' | 'Query';
export type HttpApiPaginationMode = 'None' | 'PageNumber' | 'OffsetLimit' | 'Cursor' | 'NextUrl';

export interface HttpApiAuthOptionsDto {
  mode: HttpApiAuthMode;
  authUrl?: string | null;
  httpMethod?: 'GET' | 'POST';
  contentType?: string;
  headers?: Record<string, string>;
  bodyTemplate?: string | null;
  tokenJsonPath?: string | null;
  extractFields?: Record<string, string>;
  injectLocation?: HttpApiAuthInjectLocation;
  injectName?: string;
  injectValueTemplate?: string;
  expiresInJsonPath?: string | null;
  defaultCacheSeconds?: number;
}

export interface HttpApiDriverOptionsDto {
  baseUrl?: string | null;
  defaultHeaders?: Record<string, string>;
  defaultQueryParameters?: Record<string, string>;
  requestTimeoutSeconds?: number;
  followRedirects?: boolean;
  preSyncAuth?: HttpApiAuthOptionsDto | null;
}

export interface ApiFieldMapping {
  sourcePath: string;
  targetColumn?: string;
  canonicalType?: string | null;
  isNullable?: boolean;
}

export interface HttpApiPaginationOptions {
  mode: HttpApiPaginationMode;
  startPage?: number;
  pageSize?: number;
  maxPages?: number;
  pageParamName?: string;
  pageSizeParamName?: string;
  offsetParamName?: string;
  limitParamName?: string;
  cursorParamName?: string;
  nextCursorJsonPath?: string | null;
  nextUrlJsonPath?: string | null;
  totalPagesJsonPath?: string | null;
  totalCountJsonPath?: string | null;
  hasMoreJsonPath?: string | null;
  stopWhenEmpty?: boolean;
  stopWhenLessThanPageSize?: boolean;
  requestIntervalMs?: number;
}

export interface HttpApiSourceConfig {
  endpointPath: string;
  httpMethod?: 'GET' | 'POST';
  headers?: Record<string, string>;
  queryParameters?: Record<string, string>;
  /** 命名参数：值可为纯文本，也可直接填写 DateNow() / DateUTCNow() / DateAddDays(-1, 'yyyy-MM-dd') 等内置函数 */
  parameters?: Record<string, string>;
  bodyTemplate?: string | null;
  contentType?: string;
  /** 深度数据节点路径，如 data.result.items 或 一级属性.二级属性.三级属性 */
  dataPath?: string | null;
  /** 嵌套数组一维化展开路径列表，如 ["items"] 或 ["departments", "members"] */
  unwindArrayPaths?: string[];
  preserveEmptyUnwindParent?: boolean;
  flattenNestedObjects?: boolean;
  columnNameSeparator?: string;
  fieldMappings?: ApiFieldMapping[];
  pagination?: HttpApiPaginationOptions;
  schemaSampleSize?: number;
}

export interface InspectApiSchemaRequest {
  apiConfig: HttpApiSourceConfig;
  environmentKey?: string | null;
  virtualTableName?: string | null;
}
