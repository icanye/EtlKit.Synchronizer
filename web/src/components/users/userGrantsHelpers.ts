import type { SelectGroupOption, SelectOption } from 'naive-ui';
import type {
  DataSourceShareScope,
  DbEngine,
  JobDataSourceRefResponse,
  SyncJobSummaryResponse,
} from '@/api/types';
import { ENGINE_META } from '@/constants/engines';

/** 数据源归属快捷筛选模式 */
export type DataSourceOwnershipFilter = 'ALL' | 'MINE' | 'PUBLIC';

/** 授权状态筛选模式 */
export type GrantStatusFilter = 'ALL' | 'GRANTED' | 'UNGRANTED' | 'OWNED';

/** 带引擎与归属元数据的分组数据源下拉选项 */
export interface GroupedDataSourceOption extends SelectOption {
  label: string;
  value: string;
  rawName: string;
  engine?: DbEngine | null;
  shareScope?: DataSourceShareScope | null;
  isOwnedByMe: boolean;
}

/** 未归属明确负责人时的内部筛选占位键 */
export const UNASSIGNED_OWNER_KEY = '__system__';

/** 判断数据源是否属于公共共享范围（公共只读或公共可读写） */
export function isPublicDataSourceScope(shareScope?: DataSourceShareScope | null): boolean {
  return shareScope === 'SharedReadOnly' || shareScope === 'SharedReadWrite';
}

/** 判断数据源是否归属当前登录管理员 */
export function isOwnedByCurrentUser(
  ownerUserId?: string | null,
  currentUserId?: string | null,
): boolean {
  return Boolean(currentUserId && ownerUserId && ownerUserId === currentUserId);
}

/**
 * 将作业引用的数据源去重并按「我拥有的数据源 / 公共数据源 / 其他成员数据源」三级分组：
 * - 优先归入当前登录管理员自有分组（若同时为公共数据源，渲染层会额外附带“公共”微标）；
 * - 选项 label 包含数据源名与引擎短名，确保 filterable 输入名称或引擎（如 Doris/MySQL）均可命中。
 */
export function buildGroupedDataSourceOptions(
  refs: readonly JobDataSourceRefResponse[],
  currentUserId?: string | null,
): SelectGroupOption[] {
  const uniqueMap = new Map<string, JobDataSourceRefResponse>();
  for (const item of refs) {
    if (item.id && !uniqueMap.has(item.id)) {
      uniqueMap.set(item.id, item);
    }
  }

  const mine: GroupedDataSourceOption[] = [];
  const pub: GroupedDataSourceOption[] = [];
  const others: GroupedDataSourceOption[] = [];

  for (const ds of uniqueMap.values()) {
    if (!ds.id) continue;
    const rawName = ds.name?.trim() || '未命名数据源';
    const engineLabel = ds.engine && ds.engine in ENGINE_META ? ENGINE_META[ds.engine].shortName : '';
    const ownedByMe = isOwnedByCurrentUser(ds.ownerUserId, currentUserId);
    const option: GroupedDataSourceOption = {
      label: engineLabel ? `${rawName} (${engineLabel})` : rawName,
      value: ds.id,
      rawName,
      engine: ds.engine ?? null,
      shareScope: ds.shareScope ?? null,
      isOwnedByMe: ownedByMe,
    };

    if (ownedByMe) {
      mine.push(option);
    } else if (isPublicDataSourceScope(ds.shareScope)) {
      pub.push(option);
    } else {
      others.push(option);
    }
  }

  const byName = (a: GroupedDataSourceOption, b: GroupedDataSourceOption) =>
    a.rawName.localeCompare(b.rawName, 'zh-CN');
  mine.sort(byName);
  pub.sort(byName);
  others.sort(byName);

  const groups: SelectGroupOption[] = [];
  if (mine.length > 0) {
    groups.push({
      type: 'group',
      key: 'group-mine',
      label: `我拥有的数据源 (${mine.length})`,
      children: mine,
    });
  }
  if (pub.length > 0) {
    groups.push({
      type: 'group',
      key: 'group-public',
      label: `公共数据源 (${pub.length})`,
      children: pub,
    });
  }
  if (others.length > 0) {
    groups.push({
      type: 'group',
      key: 'group-others',
      label: `其他成员数据源 (${others.length})`,
      children: others,
    });
  }
  return groups;
}

/** 从作业列表中提取去重的负责人筛选下拉选项（展示格式：displayName (@username)） */
export function collectOwnerFilterOptions(
  jobs: readonly SyncJobSummaryResponse[],
): Array<{ label: string; value: string }> {
  const ownerMap = new Map<string, string>();
  for (const job of jobs) {
    const key = job.ownerUserId || UNASSIGNED_OWNER_KEY;
    if (ownerMap.has(key)) continue;
    const display = job.ownerDisplayName?.trim();
    const username = job.ownerUsername?.trim();
    let label = '系统';
    if (display && username) {
      label = `${display} (@${username})`;
    } else if (display) {
      label = display;
    } else if (username) {
      label = `@${username}`;
    }
    ownerMap.set(key, label);
  }
  return Array.from(ownerMap.entries())
    .map(([value, label]) => ({ value, label }))
    .sort((a, b) => a.label.localeCompare(b.label, 'zh-CN'));
}

/** 收集运行环境筛选选项：优先置顶 Dev / Test / Prod，再补充自定义环境 */
export function collectEnvironmentFilterOptions(
  jobs: readonly SyncJobSummaryResponse[],
): Array<{ label: string; value: string }> {
  const presets = ['Dev', 'Test', 'Prod'];
  const seen = new Set<string>();
  const ordered: string[] = [];

  for (const env of presets) {
    seen.add(env.toLowerCase());
    ordered.push(env);
  }
  for (const job of jobs) {
    const key = job.environmentKey?.trim();
    if (key && !seen.has(key.toLowerCase())) {
      seen.add(key.toLowerCase());
      ordered.push(key);
    }
  }

  return [
    { label: '全部环境', value: 'ALL' },
    ...ordered.map((env) => ({ label: env, value: env })),
  ];
}

/** 判断作业是否命中数据源归属快捷筛选（源或目标任一数据源满足即命中） */
export function matchesDataSourceOwnership(
  job: SyncJobSummaryResponse,
  filter: DataSourceOwnershipFilter,
  currentUserId?: string | null,
): boolean {
  if (filter === 'ALL') return true;
  const refs = [...(job.sourceDataSources ?? []), ...(job.targetDataSources ?? [])];
  if (refs.length === 0) return false;
  if (filter === 'MINE') {
    return refs.some((ds) => isOwnedByCurrentUser(ds.ownerUserId, currentUserId));
  }
  return refs.some((ds) => isPublicDataSourceScope(ds.shareScope));
}
