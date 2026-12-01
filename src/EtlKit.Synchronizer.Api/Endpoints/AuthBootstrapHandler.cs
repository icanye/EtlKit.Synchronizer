using System.Data;
using System.Data.Common;
using System.Diagnostics;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Api.Mapping;
using EtlKit.Synchronizer.Api.Security;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace EtlKit.Synchronizer.Api.Endpoints;

/// <summary>
/// 平台首次初始化引导与多引擎元数据库热切换处理器：
/// 负责引导状态查询、目标元数据库连通性探测与安全防劫持校验，以及首任管理员初始化与免重启热切换。
/// </summary>
internal static class AuthBootstrapHandler
{
    private static readonly IReadOnlyList<MetadataDbProvider> SupportedProviders =
    [
        MetadataDbProvider.Sqlite,
        MetadataDbProvider.Postgres,
        MetadataDbProvider.MySql,
        MetadataDbProvider.SqlServer,
        MetadataDbProvider.Oracle
    ];

    // 串行化首次部署初始化请求，防止并发调用 POST /api/auth/setup 时产生双管理员竞态或热切换覆盖竞态。
    private static readonly SemaphoreSlim SetupGate = new(1, 1);

    /// <summary>
    /// 查询系统是否已完成初始化、当前激活元数据库引擎以及支持的五种关系型元数据库列表。
    /// </summary>
    public static async Task<IResult> GetBootstrapStatusAsync(
        DynamicSynchronizerDbContextFactory dbContextFactory,
        AuthOptions authOptions,
        CancellationToken ct)
    {
        await using SynchronizerDbContext db = await dbContextFactory.CreateDbContextAsync(ct);
        bool isInitialized = await db.UserAccounts.AsNoTracking().AnyAsync(ct);

        return Results.Ok(new AuthBootstrapStatusResponse
        {
            IsInitialized = isInitialized,
            SessionTimeoutHours = authOptions.EffectiveSessionHours,
            MetadataProvider = dbContextFactory.CurrentProvider,
            // 若既有旧版 SQLite 库已存在用户账号，即使尚未生成 bootstrap.json 也视为元数据库已就绪。
            IsDatabaseConfigured = dbContextFactory.IsDatabaseConfigured || isInitialized,
            SupportedMetadataProviders = SupportedProviders
        });
    }

    /// <summary>
    /// 在系统尚未初始化时测试候选元数据库的连通性、服务端版本、耗时及是否已存在用户表记录。
    /// 一旦系统已完成初始化，永久返回 <c>409 Conflict</c> 以彻底封堵未认证 SSRF 内网探测面。
    /// </summary>
    public static async Task<IResult> TestMetadataDatabaseAsync(
        MetadataDatabaseSetupRequest request,
        DynamicSynchronizerDbContextFactory dbContextFactory,
        SqlitePragmaConnectionInterceptor sqliteInterceptor,
        CancellationToken ct)
    {
        await using SynchronizerDbContext activeDb = await dbContextFactory.CreateDbContextAsync(ct);
        if (await activeDb.UserAccounts.AsNoTracking().AnyAsync(ct))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "系统已完成初始化",
                detail: "系统已完成初始化，禁止匿名探测目标元数据库连接。");
        }

        MetadataDatabaseConfig probeConfig = ToMetadataConfig(request, encryptedPassword: null);
        string? validationError = MetadataConnectionStringBuilder.ValidateConfig(probeConfig);
        if (validationError is not null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "元数据库配置无效",
                detail: validationError);
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            DbContextOptions<SynchronizerDbContext> probeOptions = MetadataConnectionStringBuilder.BuildDbContextOptions(
                probeConfig,
                request.Password,
                sqliteInterceptor,
                connectTimeoutSeconds: 10);

            await using var probeDb = new SynchronizerDbContext(probeOptions);
            DbConnection connection = probeDb.Database.GetDbConnection();
            await connection.OpenAsync(ct);
            string? serverVersion = connection.ServerVersion;
            stopwatch.Stop();

            bool hasExistingUsers = await ProbeHasExistingUsersAsync(probeDb, ct);

            return Results.Ok(new MetadataDatabaseTestResponse
            {
                IsSuccess = true,
                Provider = probeConfig.Provider,
                ServerVersion = serverVersion,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                HasExistingUsers = hasExistingUsers
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            stopwatch.Stop();
            string? safeError = SecretRedactor.Redact(ex.Message, 1024, request.Password);
            return Results.Ok(new MetadataDatabaseTestResponse
            {
                IsSuccess = false,
                Provider = probeConfig.Provider,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                HasExistingUsers = false,
                ErrorMessage = safeError
            });
        }
    }

    /// <summary>
    /// 首次部署初始化系统管理员账号，可选传入目标元数据库配置并完成建 9 表、加密落盘 <c>bootstrap.json</c>
    /// 与运行期免重启热切换，返回立即在新库生效的 Bearer 访问令牌。
    /// </summary>
    public static async Task<IResult> SetupInitialAdminAsync(
        SetupAdminRequest request,
        DynamicSynchronizerDbContextFactory dbContextFactory,
        MetadataBootstrapStore bootstrapStore,
        SynchronizerDatabaseInitializer databaseInitializer,
        SqlitePragmaConnectionInterceptor sqliteInterceptor,
        ICredentialProtector credentialProtector,
        IPasswordHasher passwordHasher,
        ISyncJobOrchestrator orchestrator,
        AuthOptions authOptions,
        CancellationToken ct)
    {
        if (!OpaqueBearerTokenHelper.IsValidUsername(request.Username))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "用户名格式无效",
                detail: "用户名长度须为 3..64 位，且仅允许字母、数字及 . _ - 字符。");
        }

        if (request.ConnectExistingDatabase)
        {
            if (request.Database is null)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "缺少历史元数据库配置",
                    detail: "接入已有历史元数据库时必须提供目标数据库连接配置。");
            }

            if (string.IsNullOrEmpty(request.Password))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "请输入管理员密码",
                    detail: "验证历史元数据库管理员身份时密码不能为空。");
            }
        }
        else if (!OpaqueBearerTokenHelper.IsValidPassword(request.Password))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "密码不符合长度要求",
                detail: $"密码长度必须介于 {OpaqueBearerTokenHelper.MinPasswordLength} 到 {OpaqueBearerTokenHelper.MaxPasswordLength} 个字符之间。");
        }

        string trimmedUsername = request.Username.Trim();
        string displayName = string.IsNullOrWhiteSpace(request.DisplayName)
            ? trimmedUsername
            : request.DisplayName.Trim();
        if (displayName.Length > OpaqueBearerTokenHelper.MaxDisplayNameLength)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "展示名称过长",
                detail: $"展示名称长度不得超过 {OpaqueBearerTokenHelper.MaxDisplayNameLength} 个字符。");
        }

        if (request.Database is not null)
        {
            MetadataDatabaseConfig previewConfig = ToMetadataConfig(request.Database, encryptedPassword: null);
            string? dbValidationError = MetadataConnectionStringBuilder.ValidateConfig(previewConfig);
            if (dbValidationError is not null)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "元数据库配置无效",
                    detail: dbValidationError);
            }
        }

        await SetupGate.WaitAsync(ct);
        try
        {
            // 始终在串行锁内从动态工厂获取当前最新激活上下文，防止并发热切换后误判旧库状态。
            await using SynchronizerDbContext currentDb = await dbContextFactory.CreateDbContextAsync(ct);
            if (await currentDb.UserAccounts.AsNoTracking().AnyAsync(ct))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "系统已完成初始化",
                    detail: "系统已存在管理员账号，无法重复执行首次引导初始化。");
            }

            if (request.Database is not null)
            {
                return await SetupWithDatabaseHotSwitchAsync(
                    request.Database,
                    trimmedUsername,
                    displayName,
                    request.Password,
                    request.ConnectExistingDatabase,
                    dbContextFactory,
                    bootstrapStore,
                    databaseInitializer,
                    sqliteInterceptor,
                    credentialProtector,
                    passwordHasher,
                    orchestrator,
                    authOptions,
                    ct);
            }

            DateTime nowUtc = DateTime.UtcNow;
            (UserAccount admin, AuthSession session, string rawToken) = CreateInitialAdminAndSession(
                trimmedUsername,
                displayName,
                request.Password,
                nowUtc,
                passwordHasher,
                authOptions);

            currentDb.UserAccounts.Add(admin);
            currentDb.AuthSessions.Add(session);
            await currentDb.SaveChangesAsync(ct);

            // 若老版 SQLite 库启动时尚无任何用户账号，首次引导创建管理员后立即认领存量未归属数据源与同步作业。
            await SynchronizerDatabaseInitializer.ClaimUnownedAssetsAsync(currentDb, admin.Id, ct);

            MetadataDatabaseConfig persistedConfig = BuildActiveConfigSnapshot(dbContextFactory, nowUtc);
            bootstrapStore.Save(persistedConfig);
            dbContextFactory.SwitchActiveDatabase(persistedConfig, dbContextFactory.CurrentOptions);

            return Results.Created("/api/auth/me", new AuthLoginResponse
            {
                AccessToken = rawToken,
                TokenType = AuthPolicies.SchemeName,
                ExpiresAtUtc = session.ExpiresAtUtc,
                User = ApiDtoMapper.ToResponse(admin)
            });
        }
        finally
        {
            SetupGate.Release();
        }
    }

    private static async Task<IResult> SetupWithDatabaseHotSwitchAsync(
        MetadataDatabaseSetupRequest databaseRequest,
        string trimmedUsername,
        string displayName,
        string rawPassword,
        bool connectExistingDatabase,
        DynamicSynchronizerDbContextFactory dbContextFactory,
        MetadataBootstrapStore bootstrapStore,
        SynchronizerDatabaseInitializer databaseInitializer,
        SqlitePragmaConnectionInterceptor sqliteInterceptor,
        ICredentialProtector credentialProtector,
        IPasswordHasher passwordHasher,
        ISyncJobOrchestrator orchestrator,
        AuthOptions authOptions,
        CancellationToken ct)
    {
        string? encryptedPassword = string.IsNullOrEmpty(databaseRequest.Password)
            ? null
            : credentialProtector.Protect(databaseRequest.Password);

        MetadataDatabaseConfig targetConfig = ToMetadataConfig(databaseRequest, encryptedPassword);
        DbContextOptions<SynchronizerDbContext> targetOptions = MetadataConnectionStringBuilder.BuildDbContextOptions(
            targetConfig,
            databaseRequest.Password,
            sqliteInterceptor);

        bool targetHasUsers;
        await using (var preCheckDb = new SynchronizerDbContext(targetOptions))
        {
            targetHasUsers = await ProbeHasExistingUsersAsync(preCheckDb, ct);
        }

        if (connectExistingDatabase)
        {
            if (!targetHasUsers)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "目标库为空数据库",
                    detail: "目标元数据库中未检测到历史用户账号，请使用全新初始化模式创建系统管理员。");
            }

            // 接入历史元数据库前执行幂等结构升级（如 SQLite 平滑补列）与悬挂运行清理，绝不覆盖已有数据。
            await databaseInitializer.InitializeForOptionsAsync(targetOptions, ct, seedConfiguredAdmin: false);

            await using var existingDb = new SynchronizerDbContext(targetOptions);
            string normalizedUser = OpaqueBearerTokenHelper.NormalizeUsername(trimmedUsername);
            UserAccount? existingAdmin = await existingDb.UserAccounts
                .FirstOrDefaultAsync(u => u.NormalizedUsername == normalizedUser, ct);

            // 防劫持硬门控：接入历史库必须通过目标库中既有启用管理员的真实密码校验，杜绝匿名接管他人数据库。
            DateTime nowExistingUtc = DateTime.UtcNow;
            if (existingAdmin is null ||
                !existingAdmin.IsEnabled ||
                existingAdmin.Role != UserRole.Admin ||
                (existingAdmin.LockoutEndUtc.HasValue && existingAdmin.LockoutEndUtc.Value > nowExistingUtc) ||
                !passwordHasher.VerifyPassword(rawPassword, existingAdmin.PasswordHash))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status401Unauthorized,
                    title: "历史库管理员身份验证失败",
                    detail: "用户名或密码错误，或该账号不是目标历史元数据库中已启用的系统管理员。");
            }

            (AuthSession existingSession, string existingRawToken) = AuthEndpoints.IssueSession(
                existingAdmin.Id, nowExistingUtc, authOptions);
            existingAdmin.LastLoginAtUtc = nowExistingUtc;
            existingAdmin.UpdatedAtUtc = nowExistingUtc;
            existingDb.AuthSessions.Add(existingSession);
            await existingDb.SaveChangesAsync(ct);

            targetConfig.ConfiguredAtUtc = nowExistingUtc;
            bootstrapStore.Save(targetConfig);
            dbContextFactory.SwitchActiveDatabase(targetConfig, targetOptions);
            await orchestrator.ReloadSchedulesAsync(ct);

            return Results.Ok(new AuthLoginResponse
            {
                AccessToken = existingRawToken,
                TokenType = AuthPolicies.SchemeName,
                ExpiresAtUtc = existingSession.ExpiresAtUtc,
                User = ApiDtoMapper.ToResponse(existingAdmin)
            });
        }

        // 全新初始化防劫持前置核验：在执行任何建表或初始化写入前先探测目标库是否已有用户，绝不覆盖或接管已有系统数据库。
        if (targetHasUsers)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "目标元数据库已存在用户账号",
                detail: "目标元数据库中已存在用户账号，为防止覆盖或劫持现有系统，禁止重复初始化；如需接入该历史库请验证已有管理员身份。");
        }

        // 对新目标库执行自动建 9 表、SQLite WAL 激活（如适用）、悬挂记录清理与默认 Dev/Test/Prod 环境注入。
        await databaseInitializer.InitializeForOptionsAsync(targetOptions, ct, seedConfiguredAdmin: false);

        await using var targetDb = new SynchronizerDbContext(targetOptions);
        if (await targetDb.UserAccounts.AsNoTracking().AnyAsync(ct))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "目标元数据库已存在用户账号",
                detail: "目标元数据库中已存在用户账号，无法执行首次初始化。");
        }

        DateTime nowUtc = DateTime.UtcNow;
        targetConfig.ConfiguredAtUtc = nowUtc;

        (UserAccount admin, AuthSession session, string rawToken) = CreateInitialAdminAndSession(
            trimmedUsername,
            displayName,
            rawPassword,
            nowUtc,
            passwordHasher,
            authOptions);

        targetDb.UserAccounts.Add(admin);
        targetDb.AuthSessions.Add(session);
        await targetDb.SaveChangesAsync(ct);

        await SynchronizerDatabaseInitializer.ClaimUnownedAssetsAsync(targetDb, admin.Id, ct);

        // 先原子落盘加密 bootstrap.json，再执行内存运行时原子热切换并刷新调度器，保证返回 Token 在新库立即可用且重启持久生效。
        bootstrapStore.Save(targetConfig);
        dbContextFactory.SwitchActiveDatabase(targetConfig, targetOptions);
        await orchestrator.ReloadSchedulesAsync(ct);

        return Results.Created("/api/auth/me", new AuthLoginResponse
        {
            AccessToken = rawToken,
            TokenType = AuthPolicies.SchemeName,
            ExpiresAtUtc = session.ExpiresAtUtc,
            User = ApiDtoMapper.ToResponse(admin)
        });
    }

    private static (UserAccount Admin, AuthSession Session, string RawToken) CreateInitialAdminAndSession(
        string trimmedUsername,
        string displayName,
        string rawPassword,
        DateTime nowUtc,
        IPasswordHasher passwordHasher,
        AuthOptions authOptions)
    {
        var admin = new UserAccount
        {
            Id = Guid.NewGuid(),
            Username = trimmedUsername,
            NormalizedUsername = OpaqueBearerTokenHelper.NormalizeUsername(trimmedUsername),
            DisplayName = displayName,
            PasswordHash = passwordHasher.HashPassword(rawPassword),
            Role = UserRole.Admin,
            IsEnabled = true,
            MustChangePassword = false,
            FailedLoginAttempts = 0,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc,
            LastLoginAtUtc = nowUtc
        };

        (AuthSession session, string rawToken) = AuthEndpoints.IssueSession(admin.Id, nowUtc, authOptions);
        return (admin, session, rawToken);
    }

    private static MetadataDatabaseConfig ToMetadataConfig(
        MetadataDatabaseSetupRequest request,
        string? encryptedPassword)
    {
        if (request.Provider == MetadataDbProvider.Sqlite)
        {
            return new MetadataDatabaseConfig
            {
                Provider = MetadataDbProvider.Sqlite,
                SqliteFilePath = string.IsNullOrWhiteSpace(request.SqliteFilePath)
                    ? MetadataDatabaseConfig.DefaultSqliteFilePath
                    : request.SqliteFilePath.Trim(),
                ConfiguredAtUtc = DateTime.UtcNow
            };
        }

        return new MetadataDatabaseConfig
        {
            Provider = request.Provider,
            SqliteFilePath = null,
            Host = request.Host?.Trim(),
            Port = request.Port is > 0 ? request.Port.Value : null,
            DatabaseName = request.DatabaseName?.Trim(),
            Username = request.Username?.Trim(),
            EncryptedPassword = encryptedPassword,
            UseSsl = request.UseSsl,
            TrustServerCertificate = request.TrustServerCertificate,
            ConfiguredAtUtc = DateTime.UtcNow
        };
    }

    private static MetadataDatabaseConfig BuildActiveConfigSnapshot(
        DynamicSynchronizerDbContextFactory dbContextFactory,
        DateTime nowUtc)
    {
        MetadataDatabaseConfig? current = dbContextFactory.CurrentConfig;
        if (current is not null)
        {
            return new MetadataDatabaseConfig
            {
                Provider = current.Provider,
                SqliteFilePath = current.SqliteFilePath,
                Host = current.Host,
                Port = current.Port,
                DatabaseName = current.DatabaseName,
                Username = current.Username,
                EncryptedPassword = current.EncryptedPassword,
                UseSsl = current.UseSsl,
                TrustServerCertificate = current.TrustServerCertificate,
                ConfiguredAtUtc = nowUtc
            };
        }

        return new MetadataDatabaseConfig
        {
            Provider = dbContextFactory.CurrentProvider,
            SqliteFilePath = dbContextFactory.CurrentProvider == MetadataDbProvider.Sqlite
                ? MetadataDatabaseConfig.DefaultSqliteFilePath
                : null,
            ConfiguredAtUtc = nowUtc
        };
    }

    private static async Task<bool> ProbeHasExistingUsersAsync(SynchronizerDbContext db, CancellationToken ct)
    {
        DbConnection connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(ct);
        }

        try
        {
            return await db.UserAccounts.AsNoTracking().AnyAsync(ct);
        }
        catch (DbException)
        {
            // 物理连接已建立但目标库尚未创建 UserAccounts 表（全新空库），属于正常待初始化状态。
            return false;
        }
    }
}
