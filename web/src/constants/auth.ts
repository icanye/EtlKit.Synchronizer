import type { UserRole } from '@/api/types';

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
    description: '拥有全部控制台操作权限及系统用户与角色管理权限',
  },
  Operator: {
    value: 'Operator',
    label: '运维',
    tagType: 'success',
    description: '可管理环境、数据源、同步作业、执行 DDL 与触发/取消运行',
  },
  Viewer: {
    value: 'Viewer',
    label: '只读',
    tagType: 'default',
    description: '仅可浏览配置、预览目标表 DDL 与查看运行监控诊断日志',
  },
};

export const USER_ROLE_OPTIONS: { label: string; value: UserRole }[] = [
  { label: '管理员 (Admin)', value: 'Admin' },
  { label: '运维 (Operator)', value: 'Operator' },
  { label: '只读 (Viewer)', value: 'Viewer' },
];

/** 安全提取角色中文标签 */
export function getRoleLabel(role?: UserRole | null): string {
  return role && role in USER_ROLE_META ? USER_ROLE_META[role].label : '未知';
}

/** 安全提取角色 Naive UI Tag 类型 */
export function getRoleTagType(role?: UserRole | null): 'info' | 'success' | 'default' {
  return role && role in USER_ROLE_META ? USER_ROLE_META[role].tagType : 'default';
}
