namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// 系统内置用户角色枚举，定义基于角色的访问控制（RBAC）三级权限边界。
/// </summary>
public enum UserRole
{
    /// <summary>
    /// 系统管理员：拥有全部业务读写权限及用户账号、角色与密码重置管理权限。
    /// </summary>
    Admin = 0,

    /// <summary>
    /// 运维操作员：可管理运行环境、数据源、表结构同步、作业编排以及触发或取消运行，但无权访问用户管理接口。
    /// </summary>
    Operator = 1,

    /// <summary>
    /// 只读审计员：仅可查看环境、数据源（已脱敏）、表结构差异预览、作业配置与运行历史诊断日志，禁止执行任何变更或触发动作。
    /// </summary>
    Viewer = 2
}
