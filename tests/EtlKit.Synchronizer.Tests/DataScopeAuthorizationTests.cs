using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtlKit.Synchronizer.Tests;

/// <summary>
/// 行级数据所有权隔离、公共数据源分层共享、同步作业显式授权（<c>SyncJobGrants</c>）、离职资产过户及旧 8 表 SQLite 升级全量测试套件。
/// </summary>
public sealed class DataScopeAuthorizationTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// 验证 Operator A 与 Operator B 之间的私有数据源与私有作业完全隔离：
    /// 列表互不可见、按 ID 探测/修改/删除/触发/查看运行记录统一返回 404 防 GUID 枚举，且 Operator 不可写环境、不可提权设置共享或 LocalInfile。
    /// </summary>
    [Fact]
    public async Task PrivateOwnershipIsolation_AndPrivilegedOptionGuards_ShouldIsolateOperatorsAndEnforce403Or404()
    {
        using var factory = new IsolatedScopeWebApplicationFactory(seedAdmin: true);
        using HttpClient adminClient = await CreateAuthenticatedClientAsync(
            factory, IsolatedScopeWebApplicationFactory.DefaultAdminUsername, IsolatedScopeWebApplicationFactory.DefaultAdminPassword);

        AuthUserResponse opA = await CreateUserAsync(adminClient, "op_alpha", "运维甲", "OpAlphaPass!1", UserRole.Operator);
        AuthUserResponse opB = await CreateUserAsync(adminClient, "op_beta", "运维乙", "OpBetaPass!1", UserRole.Operator);

        using HttpClient clientA = await CreateAuthenticatedClientAsync(factory, "op_alpha", "OpAlphaPass!1");
        using HttpClient clientB = await CreateAuthenticatedClientAsync(factory, "op_beta", "OpBetaPass!1");

        // 1. Operator 不可创建/更新/删除环境（403），仅可读环境（200）
        Assert.Equal(HttpStatusCode.OK, (await clientA.GetAsync("/api/environments")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await clientA.GetAsync("/api/environments/Dev")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await clientA.PostAsJsonAsync("/api/environments", new UpsertEnvironmentRequest { Key = "OpEnv", Name = "禁止" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await clientA.PostAsJsonAsync("/api/environments/Dev/update", new UpsertEnvironmentRequest { Key = "Dev", Name = "篡改" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await clientA.PostAsync("/api/environments/Dev/delete", content: null)).StatusCode);

        // 2. 非 Admin 提交 ShareScope != Private 或 TrustedForLocalInfile == true 一律返回 403
        HttpResponseMessage opShareDsResp = await clientA.PostAsJsonAsync("/api/datasources", new UpsertDataSourceRequest
        {
            Name = "IllegalShared",
            Engine = DbEngine.Postgres,
            Host = "127.0.0.1",
            Port = 5432,
            DatabaseName = "db",
            Username = "u",
            Password = "p",
            ShareScope = DataSourceShareScope.SharedReadOnly
        });
        Assert.Equal(HttpStatusCode.Forbidden, opShareDsResp.StatusCode);

        HttpResponseMessage opInfileDsResp = await clientA.PostAsJsonAsync("/api/datasources", new UpsertDataSourceRequest
        {
            Name = "IllegalInfile",
            Engine = DbEngine.MySql,
            Host = "127.0.0.1",
            Port = 3306,
            DatabaseName = "db",
            Username = "u",
            Password = "p",
            Options = new DriverProfileOptionsDto { TrustedForLocalInfile = true }
        });
        Assert.Equal(HttpStatusCode.Forbidden, opInfileDsResp.StatusCode);

        HttpResponseMessage opAdHocInfileResp = await clientA.PostAsJsonAsync("/api/datasources/test", new TestAdHocDataSourceRequest
        {
            Engine = DbEngine.MySql,
            Host = "127.0.0.1",
            Port = 3306,
            DatabaseName = "db",
            Username = "u",
            Password = "p",
            Options = new DriverProfileOptionsDto { TrustedForLocalInfile = true }
        });
        Assert.Equal(HttpStatusCode.Forbidden, opAdHocInfileResp.StatusCode);

        HttpResponseMessage opDiscoverInfileResp = await clientA.PostAsJsonAsync("/api/datasources/databases", new DiscoverDatabasesRequest
        {
            Engine = DbEngine.MySql,
            Host = "127.0.0.1",
            Port = 3306,
            Username = "u",
            Password = "p",
            Options = new DriverProfileOptionsDto { TrustedForLocalInfile = true }
        });
        Assert.Equal(HttpStatusCode.Forbidden, opDiscoverInfileResp.StatusCode);

        // 3. Operator A 创建私有数据源与私有作业
        DataSourceResponse dsA = await CreateDataSourceAsync(clientA, "AlphaPrivatePg", DbEngine.Postgres, shareScope: null);
        Assert.Equal(opA.Id, dsA.OwnerUserId);
        Assert.Equal("op_alpha", dsA.OwnerUsername);
        Assert.Equal("运维甲", dsA.OwnerDisplayName);
        Assert.Equal(DataSourceShareScope.Private, dsA.ShareScope);
        Assert.Equal(ResourceAccessLevel.Owner, dsA.EffectiveAccess);

        // Operator A 更新自有数据源也不可提权改 ShareScope 或 TrustedForLocalInfile
        HttpResponseMessage opEscalateUpdateResp = await clientA.PostAsJsonAsync($"/api/datasources/{dsA.Id}/update", new UpsertDataSourceRequest
        {
            Name = dsA.Name,
            Engine = dsA.Engine,
            Host = dsA.Host,
            Port = dsA.Port,
            DatabaseName = dsA.DatabaseName,
            Username = dsA.Username,
            ShareScope = DataSourceShareScope.SharedReadWrite
        });
        Assert.Equal(HttpStatusCode.Forbidden, opEscalateUpdateResp.StatusCode);

        SyncJobDetailResponse jobA = await CreateJobAsync(clientA, "AlphaPrivateJob", dsA.Id, dsA.Id);
        Assert.Equal(opA.Id, jobA.OwnerUserId);
        Assert.Equal("op_alpha", jobA.OwnerUsername);
        Assert.Equal(ResourceAccessLevel.Owner, jobA.EffectiveAccess);
        Assert.Equal("AlphaPrivatePg", jobA.Tasks[0].SourceDataSourceName);
        Assert.Equal(DbEngine.Postgres, jobA.Tasks[0].SourceEngine);

        Guid runAId = await SeedRunAsync(factory, jobA.Id, jobA.Name, SyncRunStatus.Running);

        // 4. Operator B 完全不可见 A 的私有数据源、作业与运行记录（列表为空，按 ID 均返 404 防枚举）
        List<DataSourceResponse> dsListB = (await clientB.GetFromJsonAsync<List<DataSourceResponse>>("/api/datasources", JsonOptions))!;
        Assert.Empty(dsListB);
        Assert.Equal(HttpStatusCode.NotFound, (await clientB.GetAsync($"/api/datasources/{dsA.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientB.GetAsync($"/api/datasources/{dsA.Id}/tables")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientB.GetAsync($"/api/datasources/{dsA.Id}/tables/orders/schema")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientB.PostAsync($"/api/datasources/{dsA.Id}/test", content: null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientB.PostAsJsonAsync($"/api/datasources/{dsA.Id}/update", new UpsertDataSourceRequest
        {
            Name = "Hijack",
            Engine = DbEngine.Postgres,
            Host = "127.0.0.1",
            Port = 5432,
            DatabaseName = "db",
            Username = "u"
        })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientB.PostAsync($"/api/datasources/{dsA.Id}/delete", content: null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientB.PostAsJsonAsync("/api/datasources/test", new TestAdHocDataSourceRequest
        {
            ExistingDataSourceId = dsA.Id,
            Engine = DbEngine.Postgres,
            Host = "127.0.0.1",
            Port = 5432,
            DatabaseName = "testdb",
            Username = "u"
        })).StatusCode);

        // B 尝试引用 A 的私有库建作业或预演 Schema -> 404
        HttpResponseMessage bCreateJobWithARef = await clientB.PostAsJsonAsync("/api/jobs", new UpsertSyncJobRequest
        {
            Name = "StealAlphaDs",
            EnvironmentKey = "Dev",
            Tasks =
            [
                new UpsertSyncTableTaskRequest { SourceDataSourceId = dsA.Id, SourceTable = "t1", TargetDataSourceId = dsA.Id, TargetTable = "t2" }
            ]
        });
        Assert.Equal(HttpStatusCode.NotFound, bCreateJobWithARef.StatusCode);

        HttpResponseMessage bSchemaPlanWithA = await clientB.PostAsJsonAsync("/api/schema/plan", new SchemaPlanRequest
        {
            SourceDataSourceId = dsA.Id,
            SourceTable = "t1",
            TargetDataSourceId = dsA.Id,
            TargetTable = "t2"
        });
        Assert.Equal(HttpStatusCode.NotFound, bSchemaPlanWithA.StatusCode);

        // B 看不到 A 的私有作业与运行记录（均返 404，传无权 jobId 筛选返空页）
        List<SyncJobSummaryResponse> jobListB = (await clientB.GetFromJsonAsync<List<SyncJobSummaryResponse>>("/api/jobs", JsonOptions))!;
        Assert.Empty(jobListB);
        Assert.Equal(HttpStatusCode.NotFound, (await clientB.GetAsync($"/api/jobs/{jobA.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientB.PostAsync($"/api/jobs/{jobA.Id}/trigger", content: null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientB.PostAsJsonAsync($"/api/jobs/{jobA.Id}/enabled", new SetJobEnabledRequest { IsEnabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientB.PostAsync($"/api/jobs/{jobA.Id}/delete", content: null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientB.GetAsync($"/api/jobs/{jobA.Id}/grants")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientB.GetAsync($"/api/runs/{runAId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await clientB.PostAsync($"/api/runs/{runAId}/cancel", content: null)).StatusCode);

        PagedRunsResponse runsForB = (await clientB.GetFromJsonAsync<PagedRunsResponse>($"/api/runs?jobId={jobA.Id}", JsonOptions))!;
        Assert.Equal(0, runsForB.TotalCount);
        Assert.Empty(runsForB.Items);

        // 5. Admin 看得到全量资产（EffectiveAccess == Admin）
        List<DataSourceResponse> adminDsList = (await adminClient.GetFromJsonAsync<List<DataSourceResponse>>("/api/datasources", JsonOptions))!;
        Assert.Single(adminDsList, d => d.Id == dsA.Id && d.EffectiveAccess == ResourceAccessLevel.Admin);
        List<SyncJobSummaryResponse> adminJobList = (await adminClient.GetFromJsonAsync<List<SyncJobSummaryResponse>>("/api/jobs", JsonOptions))!;
        Assert.Single(adminJobList, j => j.Id == jobA.Id && j.EffectiveAccess == ResourceAccessLevel.Admin);

        // 避免未使用变量告警
        Assert.NotEqual(Guid.Empty, opB.Id);
    }

    /// <summary>
    /// 验证公共数据源分级共享边界：
    /// <c>SharedReadOnly</c> 允许 Operator 作源端、禁止作目标端与 <c>/schema/apply</c>（403）、禁止修改/删除/复用凭据（403）；
    /// <c>SharedReadWrite</c> 允许 Operator 同时作源端与目标端，但仍禁止修改/删除/复用凭据（403）。
    /// </summary>
    [Fact]
    public async Task SharedDataSourceScopes_ShouldEnforceReadOnlyAndReadWriteBoundariesForOperators()
    {
        using var factory = new IsolatedScopeWebApplicationFactory(seedAdmin: true);
        using HttpClient adminClient = await CreateAuthenticatedClientAsync(
            factory, IsolatedScopeWebApplicationFactory.DefaultAdminUsername, IsolatedScopeWebApplicationFactory.DefaultAdminPassword);

        await CreateUserAsync(adminClient, "op_shared", "运维共享测试", "OpSharedPass!1", UserRole.Operator);
        using HttpClient opClient = await CreateAuthenticatedClientAsync(factory, "op_shared", "OpSharedPass!1");

        // Admin 创建 SharedReadOnly 源库、SharedReadWrite 数仓、以及私有库
        DataSourceResponse sharedRo = await CreateDataSourceAsync(adminClient, "ProdReadReplica", DbEngine.MySql, DataSourceShareScope.SharedReadOnly);
        DataSourceResponse sharedRw = await CreateDataSourceAsync(adminClient, "SharedDorisDw", DbEngine.Doris, DataSourceShareScope.SharedReadWrite);
        DataSourceResponse adminPriv = await CreateDataSourceAsync(adminClient, "AdminSecretDb", DbEngine.Postgres, DataSourceShareScope.Private);
        DataSourceResponse opOwn = await CreateDataSourceAsync(opClient, "OpPrivateTarget", DbEngine.Postgres, shareScope: null);

        // 1. Operator 列表仅看到自有 + 两个共享库，看不到 Admin 私有库，且 EffectiveAccess 精准分级
        List<DataSourceResponse> opDsList = (await opClient.GetFromJsonAsync<List<DataSourceResponse>>("/api/datasources", JsonOptions))!;
        Assert.Equal(3, opDsList.Count);
        Assert.DoesNotContain(opDsList, d => d.Id == adminPriv.Id);
        Assert.Equal(ResourceAccessLevel.ReadOnly, opDsList.Single(d => d.Id == sharedRo.Id).EffectiveAccess);
        Assert.Equal(ResourceAccessLevel.Operate, opDsList.Single(d => d.Id == sharedRw.Id).EffectiveAccess);
        Assert.Equal(ResourceAccessLevel.Owner, opDsList.Single(d => d.Id == opOwn.Id).EffectiveAccess);

        // 2. Operator 可用 SharedReadOnly 作源端 + 自有库/SharedReadWrite 作目标端成功创建作业
        SyncJobDetailResponse jobRoToRw = await CreateJobAsync(opClient, "RoToRwJob", sharedRo.Id, sharedRw.Id);
        Assert.Equal(ResourceAccessLevel.Owner, jobRoToRw.EffectiveAccess);

        // 3. Operator 尝试将 SharedReadOnly 用作目标端建作业、更新作业、或 /api/schema/apply -> 全部 403
        HttpResponseMessage jobTargetRoResp = await opClient.PostAsJsonAsync("/api/jobs", new UpsertSyncJobRequest
        {
            Name = "IllegalWriteToRo",
            EnvironmentKey = "Dev",
            Tasks =
            [
                new UpsertSyncTableTaskRequest { SourceDataSourceId = opOwn.Id, SourceTable = "s", TargetDataSourceId = sharedRo.Id, TargetTable = "t" }
            ]
        });
        Assert.Equal(HttpStatusCode.Forbidden, jobTargetRoResp.StatusCode);

        HttpResponseMessage applyToRoResp = await opClient.PostAsJsonAsync("/api/schema/apply", new SchemaApplyRequest
        {
            SourceDataSourceId = opOwn.Id,
            SourceTable = "s",
            TargetDataSourceId = sharedRo.Id,
            TargetTable = "t"
        });
        Assert.Equal(HttpStatusCode.Forbidden, applyToRoResp.StatusCode);

        // 4. Operator 不可修改、删除或复用他人共享库凭据（均返回 403，而非 404）
        foreach (DataSourceResponse sharedDs in new[] { sharedRo, sharedRw })
        {
            HttpResponseMessage updResp = await opClient.PostAsJsonAsync($"/api/datasources/{sharedDs.Id}/update", new UpsertDataSourceRequest
            {
                Name = sharedDs.Name,
                Engine = sharedDs.Engine,
                Host = sharedDs.Host,
                Port = sharedDs.Port,
                DatabaseName = sharedDs.DatabaseName,
                Username = sharedDs.Username
            });
            Assert.Equal(HttpStatusCode.Forbidden, updResp.StatusCode);

            HttpResponseMessage delResp = await opClient.PostAsync($"/api/datasources/{sharedDs.Id}/delete", content: null);
            Assert.Equal(HttpStatusCode.Forbidden, delResp.StatusCode);

            HttpResponseMessage testReuseResp = await opClient.PostAsJsonAsync("/api/datasources/test", new TestAdHocDataSourceRequest
            {
                ExistingDataSourceId = sharedDs.Id,
                Engine = sharedDs.Engine,
                Host = sharedDs.Host,
                Port = sharedDs.Port,
                DatabaseName = sharedDs.DatabaseName,
                Username = sharedDs.Username
            });
            Assert.Equal(HttpStatusCode.Forbidden, testReuseResp.StatusCode);

            HttpResponseMessage discoverReuseResp = await opClient.PostAsJsonAsync("/api/datasources/databases", new DiscoverDatabasesRequest
            {
                ExistingDataSourceId = sharedDs.Id,
                Engine = sharedDs.Engine,
                Host = sharedDs.Host,
                Port = sharedDs.Port,
                DatabaseName = sharedDs.DatabaseName,
                Username = sharedDs.Username
            });
            Assert.Equal(HttpStatusCode.Forbidden, discoverReuseResp.StatusCode);
        }
    }

    /// <summary>
    /// 验证作业共享授权（<c>SyncJobGrants</c>）全链路：
    /// Viewer 默认空视野 -> 定向授权后只读作业（含内联数据源名称与引擎快照）与运行记录、禁止触发/取消/改配；
    /// Operator 获 <c>Operate</c> 替班可触发/启停/取消，不可改配/删除/转授、不传递原创建者私有数据源引用权；
    /// Operator 降级为 Viewer 后原 <c>Operate</c> 授权实时按 <c>min(Role, Permission)</c> 失效；
    /// <c>GET /api/runs/active-count</c> 按用户可见范围精准计数。
    /// </summary>
    [Fact]
    public async Task JobGrants_ViewerDirectedReadOnly_OperatorBackup_DemotionCap_AndActiveCountIsolation()
    {
        using var factory = new IsolatedScopeWebApplicationFactory(seedAdmin: true);
        using HttpClient adminClient = await CreateAuthenticatedClientAsync(
            factory, IsolatedScopeWebApplicationFactory.DefaultAdminUsername, IsolatedScopeWebApplicationFactory.DefaultAdminPassword);

        AuthUserResponse opOwner = await CreateUserAsync(adminClient, "op_owner", "作业负责人", "OpOwnerPass!1", UserRole.Operator);
        AuthUserResponse opBackup = await CreateUserAsync(adminClient, "op_backup", "替班运维", "OpBackupPass!1", UserRole.Operator);
        AuthUserResponse viewer = await CreateUserAsync(adminClient, "biz_viewer", "业务观察员", "BizViewerPass!1", UserRole.Viewer);
        AuthUserResponse disabledUser = await CreateUserAsync(adminClient, "disabled_u", "已停用用户", "DisabledPass!1", UserRole.Viewer);
        await adminClient.PostAsJsonAsync($"/api/users/{disabledUser.Id}/update", new UpdateUserRequest
        {
            DisplayName = "已停用用户",
            Role = UserRole.Viewer,
            IsEnabled = false
        });

        using HttpClient ownerClient = await CreateAuthenticatedClientAsync(factory, "op_owner", "OpOwnerPass!1");
        using HttpClient backupClient = await CreateAuthenticatedClientAsync(factory, "op_backup", "OpBackupPass!1");
        using HttpClient viewerClient = await CreateAuthenticatedClientAsync(factory, "biz_viewer", "BizViewerPass!1");

        // 1. 选人接口仅返回已启用账号（不含禁用账号），Viewer 访问返 403
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync("/api/auth/shareable-users")).StatusCode);
        List<ShareableUserResponse> shareable = (await ownerClient.GetFromJsonAsync<List<ShareableUserResponse>>("/api/auth/shareable-users", JsonOptions))!;
        Assert.Contains(shareable, u => u.Id == opBackup.Id && u.Role == UserRole.Operator);
        Assert.Contains(shareable, u => u.Id == viewer.Id && u.Role == UserRole.Viewer);
        Assert.DoesNotContain(shareable, u => u.Id == disabledUser.Id);

        // 2. Owner 创建私有数据源与两个作业（Job1 用于共享，Job2 保持纯私有）
        DataSourceResponse ownerSrcDs = await CreateDataSourceAsync(ownerClient, "OwnerPrivateSqlSrv", DbEngine.SqlServer, null);
        DataSourceResponse ownerDstDs = await CreateDataSourceAsync(ownerClient, "OwnerPrivateDoris", DbEngine.Doris, null);
        SyncJobDetailResponse job1 = await CreateJobAsync(ownerClient, "SharedOrderJob", ownerSrcDs.Id, ownerDstDs.Id);
        SyncJobDetailResponse job2 = await CreateJobAsync(ownerClient, "UnsharedSecretJob", ownerSrcDs.Id, ownerDstDs.Id);

        Guid runJob1Id = await SeedRunAsync(factory, job1.Id, job1.Name, SyncRunStatus.Running);
        Guid runJob2Id = await SeedRunAsync(factory, job2.Id, job2.Name, SyncRunStatus.Queued);

        // 3. 授权前 Viewer 默认 0 作业、0 运行、0 活跃运行
        Assert.Empty((await viewerClient.GetFromJsonAsync<List<SyncJobSummaryResponse>>("/api/jobs", JsonOptions))!);
        Assert.Equal(0, (await viewerClient.GetFromJsonAsync<PagedRunsResponse>("/api/runs", JsonOptions))!.TotalCount);
        Assert.Equal(0, (await viewerClient.GetFromJsonAsync<ActiveRunsCountResponse>("/api/runs/active-count", JsonOptions))!.ActiveRuns);

        // 4. 校验非法授权拦截（授给 Admin / Owner / 禁用用户 / 给 Viewer 授 Operate 均返 400）
        List<AuthUserResponse> allUsers = (await adminClient.GetFromJsonAsync<List<AuthUserResponse>>("/api/users", JsonOptions))!;
        Guid adminId = allUsers.Single(u => u.Role == UserRole.Admin).Id;

        Assert.Equal(HttpStatusCode.BadRequest, (await ownerClient.PostAsJsonAsync($"/api/jobs/{job1.Id}/grants",
            new UpsertJobGrantRequest { UserId = adminId, Permission = SyncJobGrantPermission.ReadOnly })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ownerClient.PostAsJsonAsync($"/api/jobs/{job1.Id}/grants",
            new UpsertJobGrantRequest { UserId = opOwner.Id, Permission = SyncJobGrantPermission.Operate })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ownerClient.PostAsJsonAsync($"/api/jobs/{job1.Id}/grants",
            new UpsertJobGrantRequest { UserId = disabledUser.Id, Permission = SyncJobGrantPermission.ReadOnly })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ownerClient.PostAsJsonAsync($"/api/jobs/{job1.Id}/grants",
            new UpsertJobGrantRequest { UserId = viewer.Id, Permission = SyncJobGrantPermission.Operate })).StatusCode);

        // 5. Owner 自助将 Job1 授给 Viewer (ReadOnly) 与 Backup Operator (Operate)
        HttpResponseMessage grantViewerResp = await ownerClient.PostAsJsonAsync($"/api/jobs/{job1.Id}/grants",
            new UpsertJobGrantRequest { UserId = viewer.Id, Permission = SyncJobGrantPermission.ReadOnly });
        Assert.Equal(HttpStatusCode.OK, grantViewerResp.StatusCode);

        HttpResponseMessage grantBackupResp = await ownerClient.PostAsJsonAsync($"/api/jobs/{job1.Id}/grants",
            new UpsertJobGrantRequest { UserId = opBackup.Id, Permission = SyncJobGrantPermission.Operate });
        Assert.Equal(HttpStatusCode.OK, grantBackupResp.StatusCode);

        // 6. 验证 Viewer 仅见 Job1（且详情自带内联数据源名称与引擎快照）与 runJob1，绝不见 Job2/runJob2/数据源，且禁止任何写操作
        List<SyncJobSummaryResponse> viewerJobs = (await viewerClient.GetFromJsonAsync<List<SyncJobSummaryResponse>>("/api/jobs", JsonOptions))!;
        SyncJobSummaryResponse viewerJob1Summary = Assert.Single(viewerJobs);
        Assert.Equal(job1.Id, viewerJob1Summary.Id);
        Assert.Equal(ResourceAccessLevel.ReadOnly, viewerJob1Summary.EffectiveAccess);

        SyncJobDetailResponse viewerJob1Detail = (await viewerClient.GetFromJsonAsync<SyncJobDetailResponse>($"/api/jobs/{job1.Id}", JsonOptions))!;
        Assert.Equal("OwnerPrivateSqlSrv", viewerJob1Detail.Tasks[0].SourceDataSourceName);
        Assert.Equal(DbEngine.SqlServer, viewerJob1Detail.Tasks[0].SourceEngine);
        Assert.Equal("OwnerPrivateDoris", viewerJob1Detail.Tasks[0].TargetDataSourceName);
        Assert.Equal(DbEngine.Doris, viewerJob1Detail.Tasks[0].TargetEngine);

        Assert.Equal(HttpStatusCode.NotFound, (await viewerClient.GetAsync($"/api/jobs/{job2.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewerClient.GetAsync($"/api/runs/{runJob1Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await viewerClient.GetAsync($"/api/runs/{runJob2Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.PostAsync($"/api/jobs/{job1.Id}/trigger", content: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.PostAsync($"/api/runs/{runJob1Id}/cancel", content: null)).StatusCode);

        // 7. 验证 GET /api/runs/active-count 精准按可见范围隔离（Admin=2, Owner=2, Backup=1, Viewer=1）
        Assert.Equal(2, (await adminClient.GetFromJsonAsync<ActiveRunsCountResponse>("/api/runs/active-count", JsonOptions))!.ActiveRuns);
        Assert.Equal(2, (await ownerClient.GetFromJsonAsync<ActiveRunsCountResponse>("/api/runs/active-count", JsonOptions))!.ActiveRuns);
        Assert.Equal(1, (await backupClient.GetFromJsonAsync<ActiveRunsCountResponse>("/api/runs/active-count", JsonOptions))!.ActiveRuns);
        Assert.Equal(1, (await viewerClient.GetFromJsonAsync<ActiveRunsCountResponse>("/api/runs/active-count", JsonOptions))!.ActiveRuns);

        // 8. 验证 Backup Operator 替班边界：可启停、取消运行、手动触发；不可更新、删除、管理授权、也绝不可访问 Owner 私有数据源
        SyncJobSummaryResponse backupJob1 = Assert.Single((await backupClient.GetFromJsonAsync<List<SyncJobSummaryResponse>>("/api/jobs", JsonOptions))!);
        Assert.Equal(ResourceAccessLevel.Operate, backupJob1.EffectiveAccess);

        Assert.Equal(HttpStatusCode.OK, (await backupClient.PostAsJsonAsync($"/api/jobs/{job1.Id}/enabled", new SetJobEnabledRequest { IsEnabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await backupClient.PostAsync($"/api/runs/{runJob1Id}/cancel", content: null)).StatusCode);

        // 结束旧运行后允许 Backup 触发新运行
        await MarkRunFinishedAsync(factory, runJob1Id);
        HttpResponseMessage backupTriggerResp = await backupClient.PostAsync($"/api/jobs/{job1.Id}/trigger", content: null);
        Assert.Equal(HttpStatusCode.Accepted, backupTriggerResp.StatusCode);
        SyncRunSummaryResponse triggered = (await backupTriggerResp.Content.ReadFromJsonAsync<SyncRunSummaryResponse>(JsonOptions))!;
        await backupClient.PostAsync($"/api/runs/{triggered.Id}/cancel", content: null);

        // Backup 禁止改配、删除、查看/添加/删除授权（一律 403）
        Assert.Equal(HttpStatusCode.Forbidden, (await backupClient.PostAsJsonAsync($"/api/jobs/{job1.Id}/update", new UpsertSyncJobRequest
        {
            Name = job1.Name,
            EnvironmentKey = "Dev",
            Tasks = [new UpsertSyncTableTaskRequest { SourceDataSourceId = ownerSrcDs.Id, SourceTable = "a", TargetDataSourceId = ownerDstDs.Id, TargetTable = "b" }]
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await backupClient.PostAsync($"/api/jobs/{job1.Id}/delete", content: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await backupClient.GetAsync($"/api/jobs/{job1.Id}/grants")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await backupClient.PostAsJsonAsync($"/api/jobs/{job1.Id}/grants",
            new UpsertJobGrantRequest { UserId = viewer.Id, Permission = SyncJobGrantPermission.ReadOnly })).StatusCode);

        // Backup 绝不继承 Owner 私有数据源的可见性与引用权（返 404）
        Assert.Equal(HttpStatusCode.NotFound, (await backupClient.GetAsync($"/api/datasources/{ownerSrcDs.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await backupClient.PostAsJsonAsync("/api/jobs", new UpsertSyncJobRequest
        {
            Name = "BackupStealPrivateDs",
            EnvironmentKey = "Dev",
            Tasks = [new UpsertSyncTableTaskRequest { SourceDataSourceId = ownerSrcDs.Id, SourceTable = "a", TargetDataSourceId = ownerDstDs.Id, TargetTable = "b" }]
        })).StatusCode);

        // 9. 将 Backup Operator 降级为 Viewer -> 原 Operate 授权实时按 min(Role, Permission) 封顶为 ReadOnly
        HttpResponseMessage demoteResp = await adminClient.PostAsJsonAsync($"/api/users/{opBackup.Id}/update", new UpdateUserRequest
        {
            DisplayName = opBackup.DisplayName,
            Role = UserRole.Viewer,
            IsEnabled = true
        });
        Assert.Equal(HttpStatusCode.OK, demoteResp.StatusCode);

        List<SyncJobGrantResponse> grantsAfterDemote = (await adminClient.GetFromJsonAsync<List<SyncJobGrantResponse>>($"/api/users/{opBackup.Id}/grants", JsonOptions))!;
        SyncJobGrantResponse demotedGrant = Assert.Single(grantsAfterDemote);
        Assert.Equal(SyncJobGrantPermission.Operate, demotedGrant.Permission);
        Assert.Equal(SyncJobGrantPermission.ReadOnly, demotedGrant.EffectivePermission);

        SyncJobSummaryResponse backupJobAfterDemote = Assert.Single((await backupClient.GetFromJsonAsync<List<SyncJobSummaryResponse>>("/api/jobs", JsonOptions))!);
        Assert.Equal(ResourceAccessLevel.ReadOnly, backupJobAfterDemote.EffectiveAccess);
        Assert.Equal(HttpStatusCode.Forbidden, (await backupClient.PostAsync($"/api/jobs/{job1.Id}/trigger", content: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await backupClient.PostAsJsonAsync($"/api/jobs/{job1.Id}/enabled", new SetJobEnabledRequest { IsEnabled = true })).StatusCode);

        // 10. 管理员在用户侧原子同步授权（对 Viewer 拒绝 Operate -> 400；同步为 ReadOnly 覆盖生效）
        HttpResponseMessage invalidSyncResp = await adminClient.PostAsJsonAsync($"/api/users/{viewer.Id}/grants/sync", new SyncUserJobGrantsRequest
        {
            Grants = [new UserJobGrantItemRequest { SyncJobId = job2.Id, Permission = SyncJobGrantPermission.Operate }]
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidSyncResp.StatusCode);

        HttpResponseMessage validSyncResp = await adminClient.PostAsJsonAsync($"/api/users/{viewer.Id}/grants/sync", new SyncUserJobGrantsRequest
        {
            Grants = [new UserJobGrantItemRequest { SyncJobId = job2.Id, Permission = SyncJobGrantPermission.ReadOnly }]
        });
        Assert.Equal(HttpStatusCode.OK, validSyncResp.StatusCode);
        List<SyncJobSummaryResponse> viewerJobsAfterSync = (await viewerClient.GetFromJsonAsync<List<SyncJobSummaryResponse>>("/api/jobs", JsonOptions))!;
        Assert.Single(viewerJobsAfterSync, j => j.Id == job2.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await viewerClient.GetAsync($"/api/jobs/{job1.Id}")).StatusCode);

        // 11. 撤销授权后立即不可见
        Assert.Equal(HttpStatusCode.NoContent, (await ownerClient.PostAsync($"/api/jobs/{job2.Id}/grants/{viewer.Id}/delete", content: null)).StatusCode);
        Assert.Empty((await viewerClient.GetFromJsonAsync<List<SyncJobSummaryResponse>>("/api/jobs", JsonOptions))!);
    }

    /// <summary>
    /// 验证离职资产过户闭环：
    /// 删仍持有数据源或作业的用户被 409 Conflict 拦截；单作业移交与用户全量一键过户拒绝 Viewer（400）；
    /// 一键过户后接收方成为新 Owner、清理冗余 Grant，且离职账号可正常删除（204）并级联清理其被授权记录。
    /// </summary>
    [Fact]
    public async Task DepartureAssetTransfer_AndDeleteGuard_ShouldEnforce409UntilTransferred()
    {
        using var factory = new IsolatedScopeWebApplicationFactory(seedAdmin: true);
        using HttpClient adminClient = await CreateAuthenticatedClientAsync(
            factory, IsolatedScopeWebApplicationFactory.DefaultAdminUsername, IsolatedScopeWebApplicationFactory.DefaultAdminPassword);

        AuthUserResponse leaver = await CreateUserAsync(adminClient, "op_leaver", "即将离职运维", "LeaverPass!1", UserRole.Operator);
        AuthUserResponse successor = await CreateUserAsync(adminClient, "op_successor", "接任运维", "SuccessorPass!1", UserRole.Operator);
        AuthUserResponse viewer = await CreateUserAsync(adminClient, "only_viewer", "观察员", "ViewerPass!1", UserRole.Viewer);

        using HttpClient leaverClient = await CreateAuthenticatedClientAsync(factory, "op_leaver", "LeaverPass!1");
        using HttpClient successorClient = await CreateAuthenticatedClientAsync(factory, "op_successor", "SuccessorPass!1");

        DataSourceResponse leaverDs = await CreateDataSourceAsync(leaverClient, "LeaverPg", DbEngine.Postgres, null);
        SyncJobDetailResponse leaverJob1 = await CreateJobAsync(leaverClient, "LeaverJob1", leaverDs.Id, leaverDs.Id);
        SyncJobDetailResponse leaverJob2 = await CreateJobAsync(leaverClient, "LeaverJob2", leaverDs.Id, leaverDs.Id);

        // 预先把 LeaverJob1/2 授给 successor（过户后应自动清理冗余 grant）
        await leaverClient.PostAsJsonAsync($"/api/jobs/{leaverJob1.Id}/grants",
            new UpsertJobGrantRequest { UserId = successor.Id, Permission = SyncJobGrantPermission.Operate });
        await leaverClient.PostAsJsonAsync($"/api/jobs/{leaverJob2.Id}/grants",
            new UpsertJobGrantRequest { UserId = successor.Id, Permission = SyncJobGrantPermission.ReadOnly });

        // 1. 直接删除持有资产的 leaver -> 409 Conflict
        HttpResponseMessage blockedDeleteResp = await adminClient.PostAsync($"/api/users/{leaver.Id}/delete", content: null);
        Assert.Equal(HttpStatusCode.Conflict, blockedDeleteResp.StatusCode);

        // 2. 单作业过户禁止过户给 Viewer（400），过户给 successor 成功（200）并清除旧 grant
        HttpResponseMessage badJobTransferResp = await adminClient.PostAsJsonAsync($"/api/jobs/{leaverJob1.Id}/transfer-owner",
            new TransferOwnerRequest { TargetUserId = viewer.Id });
        Assert.Equal(HttpStatusCode.BadRequest, badJobTransferResp.StatusCode);

        HttpResponseMessage okJobTransferResp = await adminClient.PostAsJsonAsync($"/api/jobs/{leaverJob1.Id}/transfer-owner",
            new TransferOwnerRequest { TargetUserId = successor.Id });
        Assert.Equal(HttpStatusCode.OK, okJobTransferResp.StatusCode);
        SyncJobSummaryResponse transferredJob1 = (await okJobTransferResp.Content.ReadFromJsonAsync<SyncJobSummaryResponse>(JsonOptions))!;
        Assert.Equal(successor.Id, transferredJob1.OwnerUserId);
        Assert.Equal("op_successor", transferredJob1.OwnerUsername);

        // 3. 用户全量资产过户禁止过户给 Viewer（400）或自己（400）
        Assert.Equal(HttpStatusCode.BadRequest, (await adminClient.PostAsJsonAsync($"/api/users/{leaver.Id}/transfer-assets",
            new TransferUserAssetsRequest { TargetUserId = viewer.Id })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await adminClient.PostAsJsonAsync($"/api/users/{leaver.Id}/transfer-assets",
            new TransferUserAssetsRequest { TargetUserId = leaver.Id })).StatusCode);

        // 4. 一键过户剩余资产（1 数据源 + 1 作业）
        HttpResponseMessage transferAllResp = await adminClient.PostAsJsonAsync($"/api/users/{leaver.Id}/transfer-assets",
            new TransferUserAssetsRequest { TargetUserId = successor.Id });
        Assert.Equal(HttpStatusCode.OK, transferAllResp.StatusCode);
        TransferUserAssetsResponse summary = (await transferAllResp.Content.ReadFromJsonAsync<TransferUserAssetsResponse>(JsonOptions))!;
        Assert.Equal(1, summary.TransferredDataSources);
        Assert.Equal(1, summary.TransferredJobs);

        // 接任者现为数据源与两项作业的 Owner，且无冗余 grant
        DataSourceResponse dsForSuccessor = (await successorClient.GetFromJsonAsync<DataSourceResponse>($"/api/datasources/{leaverDs.Id}", JsonOptions))!;
        Assert.Equal(ResourceAccessLevel.Owner, dsForSuccessor.EffectiveAccess);
        List<SyncJobGrantResponse> successorGrants = (await adminClient.GetFromJsonAsync<List<SyncJobGrantResponse>>($"/api/users/{successor.Id}/grants", JsonOptions))!;
        Assert.Empty(successorGrants);

        // 给 leaver 添加一条被授权记录后删除 leaver：现已零资产，删除成功（204）且级联清理 leaver 的 SyncJobGrants
        await successorClient.PostAsJsonAsync($"/api/jobs/{leaverJob1.Id}/grants",
            new UpsertJobGrantRequest { UserId = leaver.Id, Permission = SyncJobGrantPermission.ReadOnly });

        HttpResponseMessage deleteLeaverResp = await adminClient.PostAsync($"/api/users/{leaver.Id}/delete", content: null);
        Assert.Equal(HttpStatusCode.NoContent, deleteLeaverResp.StatusCode);

        List<SyncJobGrantResponse> remainingJob1Grants = (await successorClient.GetFromJsonAsync<List<SyncJobGrantResponse>>($"/api/jobs/{leaverJob1.Id}/grants", JsonOptions))!;
        Assert.Empty(remainingJob1Grants);
    }

    /// <summary>
    /// 验证旧版 8 表 SQLite 数据库在免删库启动后自动幂等补齐 <c>OwnerUserId</c>/<c>ShareScope</c>、
    /// 创建第 9 张表 <c>SyncJobGrants</c> 并将存量资产认领给首个启用管理员（含启动自动认领与首次 <c>/api/auth/setup</c> 认领）。
    /// </summary>
    [Fact]
    public async Task LegacyEightTableSqliteDatabase_ShouldUpgradeToNineTablesAndClaimOrphanAssets()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "etlkit-sync-tests", $"legacy-8to9-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string dbPath = Path.Combine(tempDir, "legacy8.db");
        string connStr = $"Data Source={dbPath}";

        Guid legacyDsId = Guid.NewGuid();
        Guid legacyJobId = Guid.NewGuid();

        try
        {
            // 1. 构造旧版 8 表库（无 OwnerUserId/ShareScope，无 SyncJobGrants，无用户账号）并写入历史数据源与作业
            await using (var conn = new SqliteConnection(connStr))
            {
                await conn.OpenAsync();
                await using SqliteCommand cmd = conn.CreateCommand();
                cmd.CommandText = $$"""
                    CREATE TABLE "EnvironmentProfiles" ("Id" TEXT NOT NULL PRIMARY KEY, "Key" TEXT NOT NULL, "Name" TEXT NOT NULL, "Description" TEXT NULL, "VariablesJson" TEXT NOT NULL, "DefaultBatchSize" INTEGER NOT NULL, "MaxParallelTables" INTEGER NOT NULL, "DefaultCommandTimeoutSeconds" INTEGER NOT NULL, "CreatedAtUtc" TEXT NOT NULL, "UpdatedAtUtc" TEXT NOT NULL);
                    CREATE TABLE "DataSourceProfiles" ("Id" TEXT NOT NULL PRIMARY KEY, "Name" TEXT NOT NULL, "Engine" TEXT NOT NULL, "Host" TEXT NOT NULL, "Port" INTEGER NOT NULL, "DatabaseName" TEXT NOT NULL, "DefaultSchema" TEXT NULL, "Username" TEXT NOT NULL, "EncryptedPassword" TEXT NULL, "EnvironmentKey" TEXT NULL, "OptionsJson" TEXT NOT NULL, "CreatedAtUtc" TEXT NOT NULL, "UpdatedAtUtc" TEXT NOT NULL);
                    CREATE TABLE "SyncJobs" ("Id" TEXT NOT NULL PRIMARY KEY, "Name" TEXT NOT NULL, "Description" TEXT NULL, "EnvironmentKey" TEXT NOT NULL, "CronExpression" TEXT NULL, "TimeZoneId" TEXT NOT NULL, "IsEnabled" INTEGER NOT NULL, "MaxParallelTables" INTEGER NOT NULL, "MaxRetryAttempts" INTEGER NOT NULL, "ContinueOnStageFailure" INTEGER NOT NULL, "CreatedAtUtc" TEXT NOT NULL, "UpdatedAtUtc" TEXT NOT NULL);
                    CREATE TABLE "SyncTableTasks" ("Id" TEXT NOT NULL PRIMARY KEY, "SyncJobId" TEXT NOT NULL, "ExecutionStage" INTEGER NOT NULL, "IsEnabled" INTEGER NOT NULL, "SourceDataSourceId" TEXT NOT NULL, "SourceSchema" TEXT NULL, "SourceTable" TEXT NOT NULL, "ParameterizedFilterSql" TEXT NULL, "TargetDataSourceId" TEXT NOT NULL, "TargetSchema" TEXT NULL, "TargetTable" TEXT NOT NULL, "SyncMode" TEXT NOT NULL, "SchemaSyncPolicy" TEXT NOT NULL, "BatchSize" INTEGER NOT NULL, "MaxBatchBytes" INTEGER NOT NULL, "WatermarkColumn" TEXT NULL, "LastWatermarkValue" TEXT NULL, "LogicalKeyColumnsJson" TEXT NOT NULL, "ColumnMappingsJson" TEXT NOT NULL, "OracleEmptyStringPolicy" TEXT NOT NULL, "HighPrecisionNumericPolicy" TEXT NOT NULL);
                    CREATE TABLE "SyncRuns" ("Id" TEXT NOT NULL PRIMARY KEY, "SyncJobId" TEXT NOT NULL, "JobNameSnapshot" TEXT NOT NULL, "EnvironmentKey" TEXT NOT NULL, "TriggerSource" TEXT NOT NULL, "Status" TEXT NOT NULL, "TotalTables" INTEGER NOT NULL, "SucceededTables" INTEGER NOT NULL, "FailedTables" INTEGER NOT NULL, "RowsRead" INTEGER NOT NULL, "RowsWritten" INTEGER NOT NULL, "BatchesProcessed" INTEGER NOT NULL, "CreatedAtUtc" TEXT NOT NULL, "StartedAtUtc" TEXT NULL, "FinishedAtUtc" TEXT NULL, "LastHeartbeatUtc" TEXT NULL, "ErrorSummary" TEXT NULL, "DiagnosticExcerpt" TEXT NULL);
                    CREATE TABLE "SyncTableRunLogs" ("Id" TEXT NOT NULL PRIMARY KEY, "SyncRunId" TEXT NOT NULL, "SyncJobId" TEXT NOT NULL, "SyncTableTaskId" TEXT NOT NULL, "EnvironmentKey" TEXT NOT NULL, "TriggerSource" TEXT NOT NULL, "ExecutionStage" INTEGER NOT NULL, "SourceTable" TEXT NOT NULL, "TargetTable" TEXT NOT NULL, "SyncMode" TEXT NOT NULL, "Status" TEXT NOT NULL, "AttemptCount" INTEGER NOT NULL, "RowsRead" INTEGER NOT NULL, "RowsWritten" INTEGER NOT NULL, "BatchesProcessed" INTEGER NOT NULL, "NewWatermarkValue" TEXT NULL, "AutoIncrementReseededTo" INTEGER NULL, "StartedAtUtc" TEXT NULL, "FinishedAtUtc" TEXT NULL, "LastHeartbeatUtc" TEXT NULL, "ErrorSummary" TEXT NULL, "DiagnosticExcerpt" TEXT NULL);
                    CREATE TABLE "UserAccounts" ("Id" TEXT NOT NULL PRIMARY KEY, "Username" TEXT NOT NULL, "NormalizedUsername" TEXT NOT NULL, "DisplayName" TEXT NOT NULL, "PasswordHash" TEXT NOT NULL, "Role" TEXT NOT NULL, "IsEnabled" INTEGER NOT NULL, "MustChangePassword" INTEGER NOT NULL, "FailedLoginAttempts" INTEGER NOT NULL, "LockoutEndUtc" TEXT NULL, "CreatedAtUtc" TEXT NOT NULL, "UpdatedAtUtc" TEXT NOT NULL, "LastLoginAtUtc" TEXT NULL);
                    CREATE TABLE "AuthSessions" ("Id" TEXT NOT NULL PRIMARY KEY, "UserId" TEXT NOT NULL, "TokenHash" TEXT NOT NULL, "CreatedAtUtc" TEXT NOT NULL, "ExpiresAtUtc" TEXT NOT NULL, "LastUsedAtUtc" TEXT NULL, "RevokedAtUtc" TEXT NULL);
                    INSERT INTO "DataSourceProfiles" ("Id","Name","Engine","Host","Port","DatabaseName","Username","EncryptedPassword","OptionsJson","CreatedAtUtc","UpdatedAtUtc")
                    VALUES ('{{legacyDsId.ToString("D").ToUpperInvariant()}}','LegacyPg','Postgres','127.0.0.1',5432,'db','u','','{}','2026-01-01T00:00:00Z','2026-01-01T00:00:00Z');
                    INSERT INTO "SyncJobs" ("Id","Name","EnvironmentKey","TimeZoneId","IsEnabled","MaxParallelTables","MaxRetryAttempts","ContinueOnStageFailure","CreatedAtUtc","UpdatedAtUtc")
                    VALUES ('{{legacyJobId.ToString("D").ToUpperInvariant()}}','LegacyJob','Dev','UTC',1,4,2,0,'2026-01-01T00:00:00Z','2026-01-01T00:00:00Z');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            // 2. 启动 WebApplicationFactory（不配置种子管理员），先验证表结构幂等补齐，再通过 POST /api/auth/setup 触发认领
            using var factory = new IsolatedScopeWebApplicationFactory(seedAdmin: false, existingDbPath: dbPath);
            using HttpClient client = factory.CreateClient();

            HttpResponseMessage setupResp = await client.PostAsJsonAsync("/api/auth/setup", new SetupAdminRequest
            {
                Username = "first_admin",
                DisplayName = "首任管理员",
                Password = "FirstAdmin!2026"
            });
            Assert.Equal(HttpStatusCode.Created, setupResp.StatusCode);
            AuthLoginResponse login = (await setupResp.Content.ReadFromJsonAsync<AuthLoginResponse>(JsonOptions))!;

            await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<SynchronizerDbContext>();
                DataSourceProfile migratedDs = await db.DataSourceProfiles.AsNoTracking().SingleAsync(d => d.Id == legacyDsId);
                Assert.Equal(login.User.Id, migratedDs.OwnerUserId);
                Assert.Equal(DataSourceShareScope.SharedReadWrite, migratedDs.ShareScope);

                SyncJob migratedJob = await db.SyncJobs.AsNoTracking().SingleAsync(j => j.Id == legacyJobId);
                Assert.Equal(login.User.Id, migratedJob.OwnerUserId);

                // SyncJobGrants 表已可正常读写
                Assert.Equal(0, await db.SyncJobGrants.CountAsync());
            }

            // 3. 验证启动初始化器重复运行幂等无报错
            var services = new ServiceCollection();
            services.AddDbContextFactory<SynchronizerDbContext>(opt => opt.UseSqlite(connStr));
            await using ServiceProvider sp = services.BuildServiceProvider();
            var initializer = new SynchronizerDatabaseInitializer(
                sp.GetRequiredService<IDbContextFactory<SynchronizerDbContext>>(),
                NullLogger<SynchronizerDatabaseInitializer>.Instance);
            await initializer.InitializeAsync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
                // 忽略临时文件短暂句柄占用
            }
        }
    }

    /// <summary>
    /// 验证全部新增行级权限、作业授权、资产过户与活跃计数端点均已纳入 OpenAPI v1，且全站 0 个非 GET/POST 方法。
    /// </summary>
    [Fact]
    public async Task OpenApiV1_ShouldExposeAllNewScopeAndGrantRoutes_WithOnlyGetAndPostMethods()
    {
        using var factory = new IsolatedScopeWebApplicationFactory(seedAdmin: true);
        using HttpClient client = factory.CreateClient();

        string json = await client.GetStringAsync("/openapi/v1.json");
        using var doc = JsonDocument.Parse(json);
        JsonElement paths = doc.RootElement.GetProperty("paths");

        string[] expectedPaths =
        [
            "/api/auth/shareable-users",
            "/api/runs/active-count",
            "/api/jobs/{id}/grants",
            "/api/jobs/{id}/grants/{userId}/delete",
            "/api/jobs/{id}/transfer-owner",
            "/api/users/{id}/grants",
            "/api/users/{id}/grants/sync",
            "/api/users/{id}/transfer-assets"
        ];

        foreach (string expectedPath in expectedPaths)
        {
            Assert.True(paths.TryGetProperty(expectedPath, out _), $"Expected OpenAPI path '{expectedPath}' was missing.");
        }

        var forbiddenMethods = new List<string>();
        foreach (JsonProperty pathProp in paths.EnumerateObject())
        {
            foreach (JsonProperty opProp in pathProp.Value.EnumerateObject())
            {
                string method = opProp.Name.ToLowerInvariant();
                if (method is "parameters" or "servers" or "summary" or "description")
                {
                    continue;
                }

                if (method is not ("get" or "post"))
                {
                    forbiddenMethods.Add($"{method.ToUpperInvariant()} {pathProp.Name}");
                }
            }
        }

        Assert.Empty(forbiddenMethods);
    }

    private static async Task<HttpClient> CreateAuthenticatedClientAsync(
        IsolatedScopeWebApplicationFactory factory,
        string username,
        string password)
    {
        HttpClient client = factory.CreateClient();
        HttpResponseMessage resp = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Username = username,
            Password = password
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        AuthLoginResponse payload = (await resp.Content.ReadFromJsonAsync<AuthLoginResponse>(JsonOptions))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", payload.AccessToken);
        return client;
    }

    private static async Task<AuthUserResponse> CreateUserAsync(
        HttpClient adminClient,
        string username,
        string displayName,
        string password,
        UserRole role)
    {
        HttpResponseMessage resp = await adminClient.PostAsJsonAsync("/api/users", new CreateUserRequest
        {
            Username = username,
            DisplayName = displayName,
            Password = password,
            Role = role
        });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<AuthUserResponse>(JsonOptions))!;
    }

    private static async Task<DataSourceResponse> CreateDataSourceAsync(
        HttpClient client,
        string name,
        DbEngine engine,
        DataSourceShareScope? shareScope)
    {
        HttpResponseMessage resp = await client.PostAsJsonAsync("/api/datasources", new UpsertDataSourceRequest
        {
            Name = name,
            Engine = engine,
            Host = "127.0.0.1",
            Port = DataSourceProfile.GetDefaultPort(engine),
            DatabaseName = "testdb",
            Username = "u",
            Password = "p",
            ShareScope = shareScope
        });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<DataSourceResponse>(JsonOptions))!;
    }

    private static async Task<SyncJobDetailResponse> CreateJobAsync(
        HttpClient client,
        string name,
        Guid sourceDsId,
        Guid targetDsId)
    {
        HttpResponseMessage resp = await client.PostAsJsonAsync("/api/jobs", new UpsertSyncJobRequest
        {
            Name = name,
            EnvironmentKey = "Dev",
            Tasks =
            [
                new UpsertSyncTableTaskRequest
                {
                    SourceDataSourceId = sourceDsId,
                    SourceTable = "src_orders",
                    TargetDataSourceId = targetDsId,
                    TargetTable = "dst_orders",
                    SyncMode = SyncMode.FullOverwrite
                }
            ]
        });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<SyncJobDetailResponse>(JsonOptions))!;
    }

    private static async Task<Guid> SeedRunAsync(
        IsolatedScopeWebApplicationFactory factory,
        Guid jobId,
        string jobName,
        SyncRunStatus status)
    {
        Guid runId = Guid.NewGuid();
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SynchronizerDbContext>();
        db.SyncRuns.Add(new SyncRun
        {
            Id = runId,
            SyncJobId = jobId,
            JobNameSnapshot = jobName,
            EnvironmentKey = "Dev",
            TriggerSource = "Manual",
            Status = status,
            TotalTables = 1,
            CreatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        return runId;
    }

    private static async Task MarkRunFinishedAsync(IsolatedScopeWebApplicationFactory factory, Guid runId)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SynchronizerDbContext>();
        SyncRun run = await db.SyncRuns.SingleAsync(r => r.Id == runId);
        run.Status = SyncRunStatus.Succeeded;
        run.FinishedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    private sealed class IsolatedScopeWebApplicationFactory(bool seedAdmin, string? existingDbPath = null)
        : WebApplicationFactory<Program>
    {
        public const string DefaultAdminUsername = "scope_admin";
        public const string DefaultAdminPassword = "ScopeAdminPass!2026";

        private readonly string _tempDir = Path.Combine(
            Path.GetTempPath(),
            "etlkit-sync-tests",
            $"scope-test-{Guid.NewGuid():N}");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(_tempDir);
            string dbPath = existingDbPath ?? Path.Combine(_tempDir, "scope_synchronizer.db");
            string dpKeys = Path.Combine(_tempDir, "dp-keys");

            builder.UseSetting("Synchronizer:SqliteConnectionString", $"Data Source={dbPath}");
            builder.UseSetting("Synchronizer:DataProtectionKeysPath", dpKeys);

            if (seedAdmin)
            {
                builder.UseSetting("Auth:SeedAdminUsername", DefaultAdminUsername);
                builder.UseSetting("Auth:SeedAdminPassword", DefaultAdminPassword);
                builder.UseSetting("Auth:SeedAdminDisplayName", "权限测试管理员");
            }
            else
            {
                builder.UseSetting("Auth:SeedAdminUsername", string.Empty);
                builder.UseSetting("Auth:SeedAdminPassword", string.Empty);
            }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch
            {
                // 忽略临时目录短暂占用
            }
        }
    }
}
