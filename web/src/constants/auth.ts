import type {
  DataSourceShareScope,
  ResourceAccessLevel,
  SyncJobGrantPermission,
  UserRole,
} from '@/api/types';

/** 三角色 RBAC 统一展示元数据（管理员 / 运维 / 只读） */
export interface RoleMeta {
  value: UserRole;
  label: string;
  tagType: 'info' | 'success' | 'default';
  description: string;
}

export const USER_ROLE_META: Record<UserRole, RoleMeta> = {
  Admin: {
    value: 'Admin',
    label: '管理员',
    tagType: 'info',
    description: '拥有全局控制台运维权限、公共资产治理、用户授权与资产过户权限',
  },
  Operator: {
    value: 'Operator',
    label: '运维',
    tagType: 'success',
    description: '可管理本人与被授权的同步作业及数据源，只读查看环境配置与公共数据源',
  },
  Viewer: {
    value: 'Viewer',
    label: '只读',
    tagType: 'default',
    description: '仅可只读查看已授权的同步作业配置与对应运行监控脱敏日志',
  },
};

export const USER_ROLE_OPTIONS: { label: string; value: UserRole }[] = [
  { label: '管理员 (Admin)', value: 'Admin' },
  { label: '运维 (Operator)', value: 'Operator' },
  { label: '只读 (Viewer)', value: 'Viewer' },
];

/** 数据源共享范围展示元数据（由 Admin 维护，控制公共资产读写边界） */
export interface DataSourceShareScopeMeta {
  value: DataSourceShareScope;
  label: string;
  badgeText: string;
  tagType: 'default' | 'warning' | 'info';
  description: string;
}

export const DATA_SOURCE_SHARE_SCOPE_META: Record<DataSourceShareScope, DataSourceShareScopeMeta> = {
  Private: {
    value: 'Private',
    label: '创建者私有',
    badgeText: '私有',
    tagType: 'default',
    description: '仅创建者本人与管理员可见可用',
  },
  SharedReadOnly: {
    value: 'SharedReadOnly',
    label: '公共只读（仅作源）',
    badgeText: '公共·只读',
    tagType: 'warning',
    description: '所有运维可用作源库读取数据，不可选作目标写入库',
  },
  SharedReadWrite: {
    value: 'SharedReadWrite',
    label: '公共可读写',
    badgeText: '公共·可读写',
    tagType: 'info',
    description: '所有运维可用作源库或目标库，仅管理员可修改配置',
  },
};

export const DATA_SOURCE_SHARE_SCOPE_OPTIONS: { label: string; value: DataSourceShareScope }[] = [
  { label: DATA_SOURCE_SHARE_SCOPE_META.Private.label, value: 'Private' },
  { label: DATA_SOURCE_SHARE_SCOPE_META.SharedReadOnly.label, value: 'SharedReadOnly' },
  { label: DATA_SOURCE_SHARE_SCOPE_META.SharedReadWrite.label, value: 'SharedReadWrite' },
];

/** 作业共享授权档位选项 */
export const SYNC_JOB_GRANT_PERMISSION_OPTIONS: { label: string; value: SyncJobGrantPermission }[] = [
  { label: '只读查看', value: 'ReadOnly' },
  { label: '协作运维', value: 'Operate' },
];

/** 安全提取角色中文标签 */
export function getRoleLabel(role?: UserRole | null): string {
  return role && role in USER_ROLE_META ? USER_ROLE_META[role].label : '未知';
}

/** 安全提取角色 Naive UI Tag 类型 */
export function getRoleTagType(role?: UserRole | null): 'info' | 'success' | 'default' {
  return role && role in USER_ROLE_META ? USER_ROLE_META[role].tagType : 'default';
}

/** 安全提取作业共享权限中文标签 */
export function getGrantPermissionLabel(permission?: SyncJobGrantPermission | null): string {
  if (permission === 'Operate') return '协作运维';
  if (permission === 'ReadOnly') return '只读查看';
  return '只读查看';
}

/**
 * 统一消费后端下发的 effectiveAccess 判定行级操作边界：
 * - Admin / Owner：具备配置编辑、删除、共享与运行运维权限；
 * - Operate：具备只读查看配置 + 启停、触发、取消运行权限，不可编辑保存/删除/共享；
 * - ReadOnly：纯只读查看配置与脱敏日志。
 */
export function canEditResource(access?: ResourceAccessLevel | null): boolean {
  return access === 'Admin' || access === 'Owner';
}

/** 判断是否具备运行运维权限（启停调度 / 手动触发 / 取消运行） */
export function canOperateResource(access?: ResourceAccessLevel | null): boolean {
  return access === 'Admin' || access === 'Owner' || access === 'Operate';
}

/** 判断是否具备共享管理权限（增删作业授权成员） */
export function canShareResource(access?: ResourceAccessLevel | null): boolean {
  return access === 'Admin' || access === 'Owner';
}

/** 安全提取归属人显示名（优先显示名，回退用户名） */
export function formatOwnerDisplay(
  ownerDisplayName?: string | null,
  ownerUsername?: string | null,
): string {
  return ownerDisplayName?.trim() || ownerUsername?.trim() || '系统';
}
