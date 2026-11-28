namespace EtlKit.Synchronizer.Core.Enums;

/// <summary>
/// 系统内置用户角色枚举，定义基于角色的访问控制（RBAC）三级权限边界。
/// </summary>
public enum UserRole
{
    /// <summary>
    /// 系统管理员：拥有全部业务读写、全局环境配置、公共数据源共享设置、用户账号管理与离职资产过户权限。
    /// </summary>
    Admin = 0,

    /// <summary>
    /// 运维操作员：可读取全局环境，管理自有数据源与自有同步作业（并可自助共享自有作业），使用公共共享数据源，以及替班操作被授予 <c>Operate</c> 权限的共享作业。
    /// </summary>
    Operator = 1,

    /// <summary>
    /// 只读观察员：默认空视野，仅可只读查看经 <c>SyncJobGrants</c> 显式定向授权的指定同步作业及其运行监控与脱敏诊断日志；完全不可访问环境、数据源与表结构接口。
    /// </summary>
    Viewer = 2
}
