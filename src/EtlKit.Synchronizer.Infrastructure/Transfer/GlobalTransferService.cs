using System.Security.Cryptography;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace EtlKit.Synchronizer.Infrastructure.Transfer;

/// <summary>
/// 全局配置导入导出核心服务：
/// 支持环境、用户、数据源、同步作业及资产权限的按模块导出、向后兼容预检与单事务原子导入；
/// 保持原始 GUID 落库、支持脱敏与口令加密信封双模式，并强制导入后的所有作业默认处于未启用状态。
/// </summary>
public sealed class GlobalTransferService
{
    private readonly IDbContextFactory<SynchronizerDbContext> _dbContextFactory;
    private readonly ICredentialProtector _credentialProtector;
    private readonly IPasswordHasher _passwordHasher;
    private readonly ISyncJobOrchestrator _orchestrator;

    /// <summary>初始化 <see cref="GlobalTransferService"/> 实例。</summary>
    public GlobalTransferService(
        IDbContextFactory<SynchronizerDbContext> dbContextFactory,
        ICredentialProtector credentialProtector,
        IPasswordHasher passwordHasher,
        ISyncJobOrchestrator orchestrator)
    {
        ArgumentNullException.ThrowIfNull(dbContextFactory);
        ArgumentNullException.ThrowIfNull(credentialProtector);
        ArgumentNullException.ThrowIfNull(passwordHasher);
        ArgumentNullException.ThrowIfNull(orchestrator);

        _dbContextFactory = dbContextFactory;
        _credentialProtector = credentialProtector;
        _passwordHasher = passwordHasher;
        _orchestrator = orchestrator;
    }

    /// <summary>按用户勾选模块与凭据保护模式导出全局配置 JSON 包（绝不导出 AuthSessions）。</summary>
    public async Task<TransferBundle> ExportAsync(
        TransferExportRequest request,
        string exportedByUsername,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        TransferSelection sel = request.Selection ?? new TransferSelection();

        if (sel.IncludeJobs && !sel.IncludeDataSources)
        {
            throw new ArgumentException("导出同步作业时必须同时勾选导出数据源。", nameof(request));
        }

        if (request.SecretMode == TransferSecretMode.PassphraseEncrypted)
        {
            TransferPassphraseCrypto.ValidatePassphrase(request.Passphrase);
        }

        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(ct);

        var bundle = new TransferBundle
        {
            FormatVersion = TransferBundle.CurrentFormatVersion,
            AppVersion = typeof(GlobalTransferService).Assembly.GetName().Version?.ToString() ?? "1.0.0",
            ExportedAtUtc = DateTime.UtcNow,
            ExportedBy = exportedByUsername,
            SecretMode = request.SecretMode
        };

        if (sel.IncludeEnvironments)
        {
            List<EnvironmentProfile> envs = await db.EnvironmentProfiles.AsNoTracking().OrderBy(e => e.Key).ToListAsync(ct);
            bundle.Environments = envs.Select(e => new TransferEnvironmentItem
            {
                Id = e.Id,
                Key = e.Key,
                Name = e.Name,
                Description = e.Description,
                Variables = new Dictionary<string, string>(e.Variables, StringComparer.OrdinalIgnoreCase),
                DefaultBatchSize = e.DefaultBatchSize,
                MaxParallelTables = e.MaxParallelTables,
                DefaultCommandTimeoutSeconds = e.DefaultCommandTimeoutSeconds
            }).ToList();
        }

        if (sel.IncludeUsers)
        {
            List<UserAccount> users = await db.UserAccounts.AsNoTracking().OrderBy(u => u.Username).ToListAsync(ct);
            bundle.Users = users.Select(u => new TransferUserItem
            {
                Id = u.Id,
                Username = u.Username,
                DisplayName = u.DisplayName,
                PasswordHash = u.PasswordHash,
                Role = u.Role,
                IsEnabled = u.IsEnabled,
                MustChangePassword = u.MustChangePassword
            }).ToList();
        }

        var dataSourcePlaintextSecrets = new Dictionary<int, string>();
        if (sel.IncludeDataSources)
        {
            List<DataSourceProfile> dataSources = await db.DataSourceProfiles.AsNoTracking().OrderBy(d => d.Name).ToListAsync(ct);
            var dsItems = new List<TransferDataSourceItem>(dataSources.Count);
            for (int i = 0; i < dataSources.Count; i++)
            {
                DataSourceProfile d = dataSources[i];
                if (request.SecretMode == TransferSecretMode.PassphraseEncrypted &&
                    !string.IsNullOrEmpty(d.EncryptedPassword))
                {
                    string plaintext = _credentialProtector.Unprotect(d.EncryptedPassword);
                    if (!string.IsNullOrEmpty(plaintext))
                    {
                        dataSourcePlaintextSecrets[i] = plaintext;
                    }
                }

                dsItems.Add(new TransferDataSourceItem
                {
                    Id = d.Id,
                    Name = d.Name,
                    Engine = d.Engine,
                    Host = d.Host,
                    Port = d.Port,
                    DatabaseName = d.DatabaseName,
                    DefaultSchema = d.DefaultSchema,
                    Username = d.Username,
                    ProtectedPasswordEnvelope = null,
                    EnvironmentKey = d.EnvironmentKey,
                    Options = d.Options,
                    OwnerUserId = d.OwnerUserId,
                    ShareScope = d.ShareScope
                });
            }

            bundle.DataSources = dsItems;
        }

        if (sel.IncludeJobs)
        {
            List<SyncJob> jobs = await db.SyncJobs
                .AsNoTracking()
                .Include(j => j.Tasks)
                .OrderBy(j => j.Name)
                .ToListAsync(ct);

            bundle.Jobs = jobs.Select(j => new TransferJobItem
            {
                Id = j.Id,
                Name = j.Name,
                Description = j.Description,
                EnvironmentKey = j.EnvironmentKey,
                IsEnabled = j.IsEnabled,
                CronExpression = j.CronExpression,
                TimeZoneId = j.TimeZoneId,
                MaxParallelTables = j.MaxParallelTables,
                MaxRetryAttempts = j.MaxRetryAttempts,
                ContinueOnStageFailure = j.ContinueOnStageFailure,
                OwnerUserId = j.OwnerUserId,
                Tasks = j.Tasks
                    .OrderBy(t => t.ExecutionStage)
                    .ThenBy(t => t.Title ?? t.SourceTable, StringComparer.OrdinalIgnoreCase)
                    .Select(t => new TransferTableTaskItem
                    {
                        Id = t.Id,
                        Title = t.Title,
                        Description = t.Description,
                        ExecutionStage = t.ExecutionStage,
                        IsEnabled = t.IsEnabled,
                        SourceDataSourceId = t.SourceDataSourceId,
                        SourceKind = t.SourceKind,
                        SourceQuerySql = t.SourceQuerySql,
                        SourceApiConfig = t.SourceApiConfig,
                        SourceSchema = t.SourceSchema,
                        SourceTable = t.SourceTable,
                        ParameterizedFilterSql = t.ParameterizedFilterSql,
                        TargetDataSourceId = t.TargetDataSourceId,
                        TargetSchema = t.TargetSchema,
                        TargetTable = t.TargetTable,
                        SyncMode = t.SyncMode,
                        SchemaSyncPolicy = t.SchemaSyncPolicy,
                        BatchSize = t.BatchSize,
                        MaxBatchBytes = t.MaxBatchBytes,
                        WatermarkColumn = t.WatermarkColumn,
                        LastWatermarkValue = t.LastWatermarkValue,
                        LogicalKeyColumns = t.LogicalKeyColumns,
                        ColumnMappings = t.ColumnMappings,
                        OracleEmptyStringPolicy = t.OracleEmptyStringPolicy,
                        HighPrecisionNumericPolicy = t.HighPrecisionNumericPolicy
                    }).ToList()
            }).ToList();
        }

        if (sel.IncludeJobGrants)
        {
            List<SyncJobGrant> grants = await db.SyncJobGrants.AsNoTracking().ToListAsync(ct);
            bundle.JobGrants = grants.Select(g => new TransferJobGrantItem
            {
                SyncJobId = g.SyncJobId,
                UserId = g.UserId,
                Permission = g.Permission
            }).ToList();
        }

        // 当用户选择带口令导出时，以导出保护口令对整个数据载荷（含用户密码哈希与数据源密码）执行二次加密封箱；
        // 无密码（Omit）导出保持原有明文 JSON 结构不变。
        if (request.SecretMode == TransferSecretMode.PassphraseEncrypted)
        {
            TransferBundleEnvelopeCodec.Seal(bundle, dataSourcePlaintextSecrets, request.Passphrase!);
        }

        return bundle;
    }

    /// <summary>对导出包执行向后兼容校验、整包/旧版口令解密探测与各模块新建/覆盖/跳过统计预演（不修改数据库）。</summary>
    public async Task<TransferPreviewResponse> PreviewImportAsync(
        TransferImportRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        TransferBundle bundle = request.Bundle ?? new TransferBundle();
        TransferSelection sel = request.Selection ?? new TransferSelection();

        var errors = new List<string>();
        var warnings = new List<string>();
        bool requiresPassphrase = TransferBundleEnvelopeCodec.RequiresPassphrase(bundle, sel);

        ResolvedTransferPayload? payload = TryResolvePayload(bundle, sel, request.Passphrase, errors, warnings);
        if (payload is null)
        {
            // 尚未解密或版本不兼容时，依然按外层摘要回传模块条数，方便前端展示阻断提示与口令输入框
            TransferBundlePayloadCounts outerCounts = TransferBundleEnvelopeCodec.GetOuterCounts(bundle);
            return new TransferPreviewResponse
            {
                FormatVersion = bundle.FormatVersion,
                ExportedAtUtc = bundle.ExportedAtUtc,
                SecretMode = bundle.SecretMode,
                RequiresPassphrase = requiresPassphrase,
                CanImport = false,
                Modules =
                [
                    ComputeStats("Environments", sel.IncludeEnvironments, outerCounts.Environments, 0, false),
                    ComputeStats("Users", sel.IncludeUsers, outerCounts.Users, 0, false),
                    ComputeStats("DataSources", sel.IncludeDataSources, outerCounts.DataSources, 0, false),
                    ComputeStats("Jobs", sel.IncludeJobs, outerCounts.Jobs, 0, false),
                    ComputeStats("JobGrants", sel.IncludeJobGrants, outerCounts.JobGrants, 0, false)
                ],
                Errors = errors,
                Warnings = warnings
            };
        }

        ValidatePayloadItems(payload, sel, errors);

        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(ct);

        List<EnvironmentProfile> existingEnvs = await db.EnvironmentProfiles.AsNoTracking().ToListAsync(ct);
        List<UserAccount> existingUsers = await db.UserAccounts.AsNoTracking().ToListAsync(ct);
        List<DataSourceProfile> existingDs = await db.DataSourceProfiles.AsNoTracking().ToListAsync(ct);
        List<SyncJob> existingJobs = await db.SyncJobs.AsNoTracking().ToListAsync(ct);
        List<SyncJobGrant> existingGrants = await db.SyncJobGrants.AsNoTracking().ToListAsync(ct);

        bool overwrite = request.ConflictPolicy == TransferConflictPolicy.OverwriteExisting;

        var modules = new List<TransferModuleStats>
        {
            ComputeStats("Environments", sel.IncludeEnvironments, payload.Environments.Count,
                payload.Environments.Count(e => existingEnvs.Any(x => x.Id == e.Id || string.Equals(x.Key, e.Key?.Trim(), StringComparison.OrdinalIgnoreCase))),
                overwrite),
            ComputeStats("Users", sel.IncludeUsers, payload.Users.Count,
                payload.Users.Count(u => existingUsers.Any(x => x.Id == u.Id || string.Equals(x.NormalizedUsername, OpaqueBearerTokenHelper.NormalizeUsername(u.Username ?? string.Empty), StringComparison.Ordinal))),
                overwrite),
            ComputeStats("DataSources", sel.IncludeDataSources, payload.DataSources.Count,
                payload.DataSources.Count(d => existingDs.Any(x => x.Id == d.Id || string.Equals(x.Name, d.Name?.Trim(), StringComparison.OrdinalIgnoreCase))),
                overwrite),
            ComputeStats("Jobs", sel.IncludeJobs, payload.Jobs.Count,
                payload.Jobs.Count(j => existingJobs.Any(x => x.Id == j.Id || string.Equals(x.Name, j.Name?.Trim(), StringComparison.OrdinalIgnoreCase))),
                overwrite),
            ComputeStats("JobGrants", sel.IncludeJobGrants, payload.JobGrants.Count,
                payload.JobGrants.Count(g => existingGrants.Any(x => x.SyncJobId == g.SyncJobId && x.UserId == g.UserId)),
                overwrite)
        };

        if (sel.IncludeJobs && payload.Jobs.Count > 0)
        {
            warnings.Add($"安全策略：本次导入的 {payload.Jobs.Count} 个同步作业落库后将全部强制置为「未启用」状态，请确认目标库后手动开启调度。");
        }

        if (sel.IncludeDataSources && bundle.SecretMode == TransferSecretMode.Omit && payload.DataSources.Count > 0)
        {
            warnings.Add("导出包采用无密码脱敏模式（不含数据源密码）：新建数据源的密码将留空，导入后请前往「数据源」页面补填密码；覆盖既有同名数据源时会保留原有密码不变。");
        }

        return new TransferPreviewResponse
        {
            FormatVersion = bundle.FormatVersion,
            ExportedAtUtc = bundle.ExportedAtUtc,
            SecretMode = bundle.SecretMode,
            RequiresPassphrase = requiresPassphrase,
            CanImport = errors.Count == 0,
            Modules = modules,
            Errors = errors,
            Warnings = warnings
        };
    }

    /// <summary>在单个数据库事务内按依赖拓扑顺序执行全局配置导入（保持原 GUID，作业强制不启用）。</summary>
    public async Task<TransferImportResultResponse> ExecuteImportAsync(
        TransferImportRequest request,
        Guid actingAdminUserId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        TransferBundle bundle = request.Bundle ?? new TransferBundle();
        TransferSelection sel = request.Selection ?? new TransferSelection();

        var errors = new List<string>();
        var warnings = new List<string>();
        ResolvedTransferPayload? payload = TryResolvePayload(bundle, sel, request.Passphrase, errors, warnings);
        if (payload is not null)
        {
            ValidatePayloadItems(payload, sel, errors);
        }

        if (errors.Count > 0 || payload is null)
        {
            throw new ArgumentException(string.Join(" ", errors), nameof(request));
        }

        Dictionary<int, string> decryptedPasswordsByIndex = payload.DecryptedDataSourcePasswords;

        bool overwrite = request.ConflictPolicy == TransferConflictPolicy.OverwriteExisting;
        DateTime nowUtc = DateTime.UtcNow;
        var needingPassword = new List<string>();
        var generatedPasswords = new List<TransferGeneratedUserPassword>();
        var moduleStats = new List<TransferModuleStats>();

        await using SynchronizerDbContext db = await _dbContextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // 1. Environments
        int envCreated = 0, envOverwritten = 0, envSkipped = 0;
        if (sel.IncludeEnvironments)
        {
            foreach (TransferEnvironmentItem item in payload.Environments)
            {
                string key = item.Key.Trim();
                EnvironmentProfile? existing = await db.EnvironmentProfiles
                    .FirstOrDefaultAsync(e => (item.Id.HasValue && e.Id == item.Id.Value) || e.Key.ToLower() == key.ToLower(), ct);

                if (existing is not null)
                {
                    if (!overwrite)
                    {
                        envSkipped++;
                        continue;
                    }

                    existing.Name = string.IsNullOrWhiteSpace(item.Name) ? key : item.Name.Trim();
                    existing.Description = item.Description;
                    existing.Variables = item.Variables is null
                        ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(item.Variables, StringComparer.OrdinalIgnoreCase);
                    existing.DefaultBatchSize = item.DefaultBatchSize is > 0 ? item.DefaultBatchSize.Value : SyncTableTask.DefaultBatchRowCount;
                    existing.MaxParallelTables = item.MaxParallelTables is > 0 ? item.MaxParallelTables.Value : 4;
                    existing.DefaultCommandTimeoutSeconds = item.DefaultCommandTimeoutSeconds is > 0 ? item.DefaultCommandTimeoutSeconds.Value : 120;
                    existing.UpdatedAtUtc = nowUtc;
                    envOverwritten++;
                }
                else
                {
                    db.EnvironmentProfiles.Add(new EnvironmentProfile
                    {
                        Id = item.Id is { } id && id != Guid.Empty ? id : Guid.NewGuid(),
                        Key = key,
                        Name = string.IsNullOrWhiteSpace(item.Name) ? key : item.Name.Trim(),
                        Description = item.Description,
                        Variables = item.Variables is null
                            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            : new Dictionary<string, string>(item.Variables, StringComparer.OrdinalIgnoreCase),
                        DefaultBatchSize = item.DefaultBatchSize is > 0 ? item.DefaultBatchSize.Value : SyncTableTask.DefaultBatchRowCount,
                        MaxParallelTables = item.MaxParallelTables is > 0 ? item.MaxParallelTables.Value : 4,
                        DefaultCommandTimeoutSeconds = item.DefaultCommandTimeoutSeconds is > 0 ? item.DefaultCommandTimeoutSeconds.Value : 120,
                        CreatedAtUtc = nowUtc,
                        UpdatedAtUtc = nowUtc
                    });
                    envCreated++;
                }
            }

            await db.SaveChangesAsync(ct);
        }

        moduleStats.Add(new TransferModuleStats
        {
            Module = "Environments",
            Selected = sel.IncludeEnvironments,
            TotalInBundle = payload.Environments.Count,
            ToCreate = envCreated,
            ToOverwrite = envOverwritten,
            ToSkip = envSkipped
        });

        // 2. Users
        int userCreated = 0, userOverwritten = 0, userSkipped = 0;
        if (sel.IncludeUsers)
        {
            foreach (TransferUserItem item in payload.Users)
            {
                string username = item.Username.Trim();
                string normalized = OpaqueBearerTokenHelper.NormalizeUsername(username);
                UserAccount? existing = await db.UserAccounts
                    .FirstOrDefaultAsync(u => (item.Id.HasValue && u.Id == item.Id.Value) || u.NormalizedUsername == normalized, ct);

                if (existing is not null)
                {
                    if (!overwrite || existing.Id == actingAdminUserId)
                    {
                        // 为防误操作锁死当前执行导入的管理员账号，始终跳过覆盖当前登录管理员
                        if (existing.Id == actingAdminUserId && overwrite)
                        {
                            warnings.Add($"已跳过覆盖当前登录管理员账号 '{existing.Username}'，防止锁死自身会话。");
                        }

                        userSkipped++;
                        continue;
                    }

                    existing.DisplayName = string.IsNullOrWhiteSpace(item.DisplayName) ? username : item.DisplayName.Trim();
                    existing.Role = item.Role ?? existing.Role;
                    existing.IsEnabled = item.IsEnabled ?? true;
                    existing.MustChangePassword = item.MustChangePassword ?? false;
                    if (!string.IsNullOrWhiteSpace(item.PasswordHash) && !request.ResetImportedUserPasswords)
                    {
                        existing.PasswordHash = item.PasswordHash;
                    }

                    existing.UpdatedAtUtc = nowUtc;
                    userOverwritten++;
                }
                else
                {
                    string passwordHash;
                    bool mustChange = item.MustChangePassword ?? false;
                    if (request.ResetImportedUserPasswords || string.IsNullOrWhiteSpace(item.PasswordHash))
                    {
                        string initialPwd = GenerateRandomInitialPassword();
                        passwordHash = _passwordHasher.HashPassword(initialPwd);
                        mustChange = true;
                        generatedPasswords.Add(new TransferGeneratedUserPassword
                        {
                            Username = username,
                            InitialPassword = initialPwd
                        });
                    }
                    else
                    {
                        passwordHash = item.PasswordHash;
                    }

                    db.UserAccounts.Add(new UserAccount
                    {
                        Id = item.Id is { } id && id != Guid.Empty ? id : Guid.NewGuid(),
                        Username = username,
                        NormalizedUsername = normalized,
                        DisplayName = string.IsNullOrWhiteSpace(item.DisplayName) ? username : item.DisplayName.Trim(),
                        PasswordHash = passwordHash,
                        Role = item.Role ?? UserRole.Viewer,
                        IsEnabled = item.IsEnabled ?? true,
                        MustChangePassword = mustChange,
                        CreatedAtUtc = nowUtc,
                        UpdatedAtUtc = nowUtc
                    });
                    userCreated++;
                }
            }

            await db.SaveChangesAsync(ct);
        }

        moduleStats.Add(new TransferModuleStats
        {
            Module = "Users",
            Selected = sel.IncludeUsers,
            TotalInBundle = payload.Users.Count,
            ToCreate = userCreated,
            ToOverwrite = userOverwritten,
            ToSkip = userSkipped
        });

        HashSet<Guid> validUserIds = (await db.UserAccounts.AsNoTracking().Select(u => u.Id).ToListAsync(ct)).ToHashSet();

        // 3. DataSources
        int dsCreated = 0, dsOverwritten = 0, dsSkipped = 0;
        if (sel.IncludeDataSources)
        {
            for (int i = 0; i < payload.DataSources.Count; i++)
            {
                TransferDataSourceItem item = payload.DataSources[i];
                string dsName = item.Name.Trim();
                await EnsureEnvironmentExistsAsync(db, item.EnvironmentKey, nowUtc, warnings, ct);

                DataSourceProfile? existing = await db.DataSourceProfiles
                    .FirstOrDefaultAsync(d => (item.Id.HasValue && d.Id == item.Id.Value) || d.Name.ToLower() == dsName.ToLower(), ct);

                Guid effectiveOwnerId = item.OwnerUserId is { } oid && validUserIds.Contains(oid)
                    ? oid
                    : actingAdminUserId;

                bool hasDecryptedPwd = decryptedPasswordsByIndex.TryGetValue(i, out string? plainPwd) && !string.IsNullOrEmpty(plainPwd);
                DriverProfileOptions normalizedOptions = NormalizeDriverOptions(item.Options);

                if (existing is not null)
                {
                    if (!overwrite)
                    {
                        dsSkipped++;
                        continue;
                    }

                    existing.Name = dsName;
                    existing.Engine = item.Engine;
                    existing.Host = (item.Host ?? string.Empty).Trim();
                    existing.Port = item.Port ?? 0;
                    existing.DatabaseName = (item.DatabaseName ?? string.Empty).Trim();
                    existing.DefaultSchema = string.IsNullOrWhiteSpace(item.DefaultSchema) ? null : item.DefaultSchema.Trim();
                    existing.Username = (item.Username ?? string.Empty).Trim();
                    existing.EnvironmentKey = string.IsNullOrWhiteSpace(item.EnvironmentKey) ? null : item.EnvironmentKey.Trim();
                    existing.Options = normalizedOptions;
                    existing.OwnerUserId = effectiveOwnerId;
                    existing.ShareScope = item.ShareScope ?? DataSourceShareScope.Private;
                    if (hasDecryptedPwd)
                    {
                        existing.EncryptedPassword = _credentialProtector.Protect(plainPwd!);
                    }

                    existing.UpdatedAtUtc = nowUtc;
                    dsOverwritten++;
                }
                else
                {
                    string encryptedPwd = hasDecryptedPwd ? _credentialProtector.Protect(plainPwd!) : string.Empty;
                    if (!hasDecryptedPwd && item.Engine != DbEngine.HttpApi)
                    {
                        needingPassword.Add(dsName);
                    }

                    db.DataSourceProfiles.Add(new DataSourceProfile
                    {
                        Id = item.Id is { } id && id != Guid.Empty ? id : Guid.NewGuid(),
                        Name = dsName,
                        Engine = item.Engine,
                        Host = (item.Host ?? string.Empty).Trim(),
                        Port = item.Port ?? 0,
                        DatabaseName = (item.DatabaseName ?? string.Empty).Trim(),
                        DefaultSchema = string.IsNullOrWhiteSpace(item.DefaultSchema) ? null : item.DefaultSchema.Trim(),
                        Username = (item.Username ?? string.Empty).Trim(),
                        EncryptedPassword = encryptedPwd,
                        EnvironmentKey = string.IsNullOrWhiteSpace(item.EnvironmentKey) ? null : item.EnvironmentKey.Trim(),
                        Options = normalizedOptions,
                        OwnerUserId = effectiveOwnerId,
                        ShareScope = item.ShareScope ?? DataSourceShareScope.Private,
                        CreatedAtUtc = nowUtc,
                        UpdatedAtUtc = nowUtc
                    });
                    dsCreated++;
                }
            }

            await db.SaveChangesAsync(ct);
        }

        moduleStats.Add(new TransferModuleStats
        {
            Module = "DataSources",
            Selected = sel.IncludeDataSources,
            TotalInBundle = payload.DataSources.Count,
            ToCreate = dsCreated,
            ToOverwrite = dsOverwritten,
            ToSkip = dsSkipped
        });

        HashSet<Guid> validDsIds = (await db.DataSourceProfiles.AsNoTracking().Select(d => d.Id).ToListAsync(ct)).ToHashSet();

        // 4. Jobs & Tasks（所有导入作业强制 IsEnabled = false）
        int jobCreated = 0, jobOverwritten = 0, jobSkipped = 0;
        if (sel.IncludeJobs)
        {
            foreach (TransferJobItem item in payload.Jobs)
            {
                string jobName = item.Name.Trim();
                string envKey = string.IsNullOrWhiteSpace(item.EnvironmentKey) ? "Dev" : item.EnvironmentKey.Trim();
                await EnsureEnvironmentExistsAsync(db, envKey, nowUtc, warnings, ct);

                // 核验该作业内所有子任务引用的源/目标数据源 GUID 均存在于目标库
                bool missingRef = item.Tasks.Any(t => !validDsIds.Contains(t.SourceDataSourceId) || !validDsIds.Contains(t.TargetDataSourceId));
                if (missingRef)
                {
                    warnings.Add($"同步作业 '{jobName}' 引用的源或目标数据源 GUID 在目标库中不存在，已跳过该作业。");
                    jobSkipped++;
                    continue;
                }

                Guid effectiveOwnerId = item.OwnerUserId is { } oid && validUserIds.Contains(oid)
                    ? oid
                    : actingAdminUserId;

                SyncJob? existing = await db.SyncJobs
                    .Include(j => j.Tasks)
                    .FirstOrDefaultAsync(j => (item.Id.HasValue && j.Id == item.Id.Value) || j.Name.ToLower() == jobName.ToLower(), ct);

                if (existing is not null)
                {
                    if (!overwrite)
                    {
                        jobSkipped++;
                        continue;
                    }

                    existing.Name = jobName;
                    existing.Description = item.Description;
                    existing.EnvironmentKey = envKey;
                    // 安全硬约束：导入的所有作业一律强制置为不启用
                    existing.IsEnabled = false;
                    existing.CronExpression = string.IsNullOrWhiteSpace(item.CronExpression) ? null : item.CronExpression.Trim();
                    existing.TimeZoneId = string.IsNullOrWhiteSpace(item.TimeZoneId) ? "UTC" : item.TimeZoneId.Trim();
                    existing.MaxParallelTables = item.MaxParallelTables is > 0 ? item.MaxParallelTables.Value : 4;
                    existing.MaxRetryAttempts = item.MaxRetryAttempts is >= 0 and <= 10 ? item.MaxRetryAttempts.Value : 2;
                    existing.ContinueOnStageFailure = item.ContinueOnStageFailure ?? false;
                    existing.OwnerUserId = effectiveOwnerId;
                    existing.UpdatedAtUtc = nowUtc;

                    db.SyncTableTasks.RemoveRange(existing.Tasks);
                    existing.Tasks.Clear();
                    List<SyncTableTask> rebuiltTasks = BuildNormalizedTasks(item.Tasks, existing.Id, request.PreserveWatermarks);
                    foreach (SyncTableTask rebuilt in rebuiltTasks)
                    {
                        db.SyncTableTasks.Add(rebuilt);
                        if (!existing.Tasks.Contains(rebuilt))
                        {
                            existing.Tasks.Add(rebuilt);
                        }
                    }

                    jobOverwritten++;
                }
                else
                {
                    Guid jobId = item.Id is { } id && id != Guid.Empty ? id : Guid.NewGuid();
                    var newJob = new SyncJob
                    {
                        Id = jobId,
                        Name = jobName,
                        Description = item.Description,
                        EnvironmentKey = envKey,
                        // 安全硬约束：导入的所有作业一律强制置为不启用
                        IsEnabled = false,
                        CronExpression = string.IsNullOrWhiteSpace(item.CronExpression) ? null : item.CronExpression.Trim(),
                        TimeZoneId = string.IsNullOrWhiteSpace(item.TimeZoneId) ? "UTC" : item.TimeZoneId.Trim(),
                        MaxParallelTables = item.MaxParallelTables is > 0 ? item.MaxParallelTables.Value : 4,
                        MaxRetryAttempts = item.MaxRetryAttempts is >= 0 and <= 10 ? item.MaxRetryAttempts.Value : 2,
                        ContinueOnStageFailure = item.ContinueOnStageFailure ?? false,
                        OwnerUserId = effectiveOwnerId,
                        CreatedAtUtc = nowUtc,
                        UpdatedAtUtc = nowUtc,
                        Tasks = BuildNormalizedTasks(item.Tasks, jobId, request.PreserveWatermarks)
                    };
                    db.SyncJobs.Add(newJob);
                    jobCreated++;
                }
            }

            await db.SaveChangesAsync(ct);
        }

        moduleStats.Add(new TransferModuleStats
        {
            Module = "Jobs",
            Selected = sel.IncludeJobs,
            TotalInBundle = payload.Jobs.Count,
            ToCreate = jobCreated,
            ToOverwrite = jobOverwritten,
            ToSkip = jobSkipped
        });

        // 5. JobGrants
        int grantCreated = 0, grantOverwritten = 0, grantSkipped = 0;
        if (sel.IncludeJobGrants)
        {
            HashSet<Guid> validJobIds = (await db.SyncJobs.AsNoTracking().Select(j => j.Id).ToListAsync(ct)).ToHashSet();
            foreach (TransferJobGrantItem item in payload.JobGrants)
            {
                if (!validJobIds.Contains(item.SyncJobId) || !validUserIds.Contains(item.UserId))
                {
                    warnings.Add($"资产权限 ({item.SyncJobId} -> {item.UserId}) 引用的作业或用户不存在，已跳过。");
                    grantSkipped++;
                    continue;
                }

                SyncJobGrant? existing = await db.SyncJobGrants
                    .FirstOrDefaultAsync(g => g.SyncJobId == item.SyncJobId && g.UserId == item.UserId, ct);

                if (existing is not null)
                {
                    if (!overwrite)
                    {
                        grantSkipped++;
                        continue;
                    }

                    existing.Permission = item.Permission ?? SyncJobGrantPermission.ReadOnly;
                    existing.GrantedByUserId = actingAdminUserId;
                    existing.GrantedAtUtc = nowUtc;
                    grantOverwritten++;
                }
                else
                {
                    db.SyncJobGrants.Add(new SyncJobGrant
                    {
                        SyncJobId = item.SyncJobId,
                        UserId = item.UserId,
                        Permission = item.Permission ?? SyncJobGrantPermission.ReadOnly,
                        GrantedByUserId = actingAdminUserId,
                        GrantedAtUtc = nowUtc
                    });
                    grantCreated++;
                }
            }

            await db.SaveChangesAsync(ct);
        }

        moduleStats.Add(new TransferModuleStats
        {
            Module = "JobGrants",
            Selected = sel.IncludeJobGrants,
            TotalInBundle = payload.JobGrants.Count,
            ToCreate = grantCreated,
            ToOverwrite = grantOverwritten,
            ToSkip = grantSkipped
        });

        await tx.CommitAsync(ct);

        if (sel.IncludeJobs && (jobCreated > 0 || jobOverwritten > 0))
        {
            await _orchestrator.ReloadSchedulesAsync(ct);
        }

        return new TransferImportResultResponse
        {
            Modules = moduleStats,
            DataSourcesNeedingPassword = needingPassword,
            GeneratedUserPasswords = generatedPasswords,
            Warnings = warnings
        };
    }

    /// <summary>
    /// 校验导出包版本与模块依赖，并解封 v2 整包加密信封或解密 v1 旧版数据源凭据信封；
    /// 当版本不受支持或缺少/错误口令导致无法还原载荷时返回 <see langword="null"/> 并写入阻断错误。
    /// </summary>
    private static ResolvedTransferPayload? TryResolvePayload(
        TransferBundle bundle,
        TransferSelection sel,
        string? passphrase,
        List<string> errors,
        List<string> warnings)
    {
        // 仅做向后兼容：拒绝高于当前系统版本的导出包，老版本包（<= CurrentFormatVersion）自动补齐默认值
        if (bundle.FormatVersion > TransferBundle.CurrentFormatVersion)
        {
            errors.Add($"导出包格式版本 (v{bundle.FormatVersion}) 高于当前系统支持版本 (v{TransferBundle.CurrentFormatVersion})，请升级系统后再导入。");
            return null;
        }

        if (bundle.FormatVersion <= 0)
        {
            warnings.Add("导出包未声明格式版本号，已按旧版兼容模式解析并自动补齐缺失字段默认值。");
        }

        if (!sel.IncludeEnvironments && !sel.IncludeUsers && !sel.IncludeDataSources && !sel.IncludeJobs && !sel.IncludeJobGrants)
        {
            errors.Add("请至少勾选一个要导入的数据模块。");
        }

        // 作业与数据源强耦合硬门控
        if (sel.IncludeJobs && !sel.IncludeDataSources)
        {
            errors.Add("勾选导入「同步作业」时，必须同时勾选导入「数据源」。");
        }

        // v2 整包二次加密路径：任何模块的预检与导入都必须先凭导出保护口令完成整包认证解密
        if (bundle.HasEncryptedPayload)
        {
            if (string.IsNullOrEmpty(passphrase))
            {
                errors.Add("该导出包采用口令整包二次加密，请输入导出时设置的保护口令。");
                return null;
            }

            try
            {
                return TransferBundleEnvelopeCodec.Unseal(bundle, passphrase);
            }
            catch (CryptographicException ex)
            {
                errors.Add(ex.Message);
                return null;
            }
        }

        // 无密码（Omit）导出及 v1 逐数据源加密旧包兼容路径
        var decryptedPasswords = new Dictionary<int, string>();
        if (TransferBundleEnvelopeCodec.RequiresPassphrase(bundle, sel))
        {
            if (string.IsNullOrEmpty(passphrase))
            {
                errors.Add("该导出包采用口令加密数据源密码，请输入导出时设置的保护口令。");
            }
            else
            {
                try
                {
                    for (int i = 0; i < bundle.DataSources.Count; i++)
                    {
                        string? envStr = bundle.DataSources[i].ProtectedPasswordEnvelope;
                        if (!string.IsNullOrEmpty(envStr))
                        {
                            decryptedPasswords[i] = TransferPassphraseCrypto.Decrypt(envStr, passphrase);
                        }
                    }
                }
                catch (CryptographicException ex)
                {
                    errors.Add(ex.Message);
                }
            }
        }

        return new ResolvedTransferPayload(
            bundle.Environments,
            bundle.Users,
            bundle.DataSources,
            bundle.Jobs,
            bundle.JobGrants,
            decryptedPasswords);
    }

    private static void ValidatePayloadItems(
        ResolvedTransferPayload payload,
        TransferSelection sel,
        List<string> errors)
    {
        if (sel.IncludeEnvironments)
        {
            foreach (TransferEnvironmentItem env in payload.Environments)
            {
                if (string.IsNullOrWhiteSpace(env.Key))
                {
                    errors.Add("存在缺少必填字段 Key 的环境配置记录。");
                    break;
                }
            }
        }

        if (sel.IncludeUsers)
        {
            foreach (TransferUserItem u in payload.Users)
            {
                if (string.IsNullOrWhiteSpace(u.Username))
                {
                    errors.Add("存在缺少必填字段 Username 的用户记录。");
                    break;
                }
            }
        }

        if (sel.IncludeDataSources)
        {
            foreach (TransferDataSourceItem ds in payload.DataSources)
            {
                if (string.IsNullOrWhiteSpace(ds.Name))
                {
                    errors.Add("存在缺少必填字段 Name 的数据源记录。");
                    break;
                }

                if (!Enum.IsDefined(ds.Engine))
                {
                    errors.Add($"数据源 '{ds.Name}' 包含不受支持的引擎类型 '{ds.Engine}'。");
                }
            }
        }

        if (sel.IncludeJobs)
        {
            foreach (TransferJobItem job in payload.Jobs)
            {
                if (string.IsNullOrWhiteSpace(job.Name))
                {
                    errors.Add("存在缺少必填字段 Name 的同步作业记录。");
                    break;
                }

                foreach (TransferTableTaskItem task in job.Tasks)
                {
                    if (string.IsNullOrWhiteSpace(task.TargetTable))
                    {
                        errors.Add($"作业 '{job.Name}' 中存在缺少必填字段 TargetTable 的子任务。");
                    }

                    SyncSourceKind kind = task.SourceKind ?? SyncSourceKind.Table;
                    if (kind == SyncSourceKind.CustomSql &&
                        !CustomQuerySqlGuard.TryValidateReadOnlyQuery(task.SourceQuerySql, out _, out string? sqlErr))
                    {
                        errors.Add($"作业 '{job.Name}' 的自定义 SQL 子任务未通过只读安全校验：{sqlErr}");
                    }
                    else if (kind != SyncSourceKind.HttpApi)
                    {
                        string? filterErr = FilterSqlGuard.Validate(task.ParameterizedFilterSql);
                        if (filterErr is not null)
                        {
                            errors.Add($"作业 '{job.Name}' 的过滤条件未通过安全校验：{filterErr}");
                        }
                    }
                }
            }
        }
    }

    private static List<SyncTableTask> BuildNormalizedTasks(
        List<TransferTableTaskItem> items,
        Guid jobId,
        bool preserveWatermarks)
    {
        var list = new List<SyncTableTask>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            TransferTableTaskItem t = items[i];
            SyncSourceKind kind = t.SourceKind ?? SyncSourceKind.Table;
            string targetTable = t.TargetTable.Trim();
            string sourceTable = kind == SyncSourceKind.CustomSql
                ? (string.IsNullOrWhiteSpace(t.SourceTable) ? $"[SQL] {targetTable}" : t.SourceTable.Trim())
                : kind == SyncSourceKind.HttpApi
                    ? (string.IsNullOrWhiteSpace(t.SourceTable) ? $"[API] {targetTable}" : t.SourceTable.Trim())
                    : (t.SourceTable ?? string.Empty).Trim();

            list.Add(new SyncTableTask
            {
                Id = t.Id is { } tid && tid != Guid.Empty ? tid : Guid.NewGuid(),
                SyncJobId = jobId,
                Title = string.IsNullOrWhiteSpace(t.Title) ? $"State {i + 1}" : t.Title.Trim(),
                Description = string.IsNullOrWhiteSpace(t.Description) ? null : t.Description.Trim(),
                ExecutionStage = t.ExecutionStage is > 0 ? t.ExecutionStage.Value : 1,
                IsEnabled = t.IsEnabled ?? true,
                SourceDataSourceId = t.SourceDataSourceId,
                SourceKind = kind,
                SourceQuerySql = kind == SyncSourceKind.CustomSql ? t.SourceQuerySql : null,
                SourceApiConfig = kind == SyncSourceKind.HttpApi ? t.SourceApiConfig : null,
                SourceSchema = (kind is SyncSourceKind.CustomSql or SyncSourceKind.HttpApi) ? null : t.SourceSchema,
                SourceTable = sourceTable,
                ParameterizedFilterSql = kind == SyncSourceKind.HttpApi ? null : t.ParameterizedFilterSql,
                TargetDataSourceId = t.TargetDataSourceId,
                TargetSchema = t.TargetSchema,
                TargetTable = targetTable,
                SyncMode = t.SyncMode ?? SyncMode.FullOverwrite,
                SchemaSyncPolicy = t.SchemaSyncPolicy ?? SchemaSyncPolicy.AutoSyncSafeAdditive,
                BatchSize = t.BatchSize is > 0 ? t.BatchSize.Value : SyncTableTask.DefaultBatchRowCount,
                MaxBatchBytes = t.MaxBatchBytes is > 0 ? t.MaxBatchBytes.Value : SyncTableTask.DefaultMaxBatchBytes,
                WatermarkColumn = string.IsNullOrWhiteSpace(t.WatermarkColumn) ? null : t.WatermarkColumn.Trim(),
                LastWatermarkValue = preserveWatermarks ? t.LastWatermarkValue : null,
                LogicalKeyColumns = t.LogicalKeyColumns?.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList() ?? [],
                ColumnMappings = t.ColumnMappings?.Where(m => m is not null).ToList() ?? [],
                OracleEmptyStringPolicy = t.OracleEmptyStringPolicy ?? OracleEmptyStringPolicy.RelaxColumnNullability,
                HighPrecisionNumericPolicy = t.HighPrecisionNumericPolicy ?? HighPrecisionNumericPolicy.PassThroughAsStringOrRound
            });
        }

        return list;
    }

    private static DriverProfileOptions NormalizeDriverOptions(DriverProfileOptions? src)
    {
        if (src is null)
        {
            return new DriverProfileOptions();
        }

        src.ExtraSafeParameters = src.ExtraSafeParameters is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(src.ExtraSafeParameters, StringComparer.OrdinalIgnoreCase);
        src.Doris ??= new DorisDriverOptions();
        src.Doris.BeHostMap = src.Doris.BeHostMap is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(src.Doris.BeHostMap, StringComparer.OrdinalIgnoreCase);
        src.HttpApi ??= new HttpApiDriverOptions();
        src.HttpApi.PreSyncAuth ??= new HttpApiAuthOptions();
        return src;
    }

    private static async Task EnsureEnvironmentExistsAsync(
        SynchronizerDbContext db,
        string? envKey,
        DateTime nowUtc,
        List<string> warnings,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(envKey))
        {
            return;
        }

        string trimmed = envKey.Trim();
        bool exists = await db.EnvironmentProfiles.AnyAsync(e => e.Key.ToLower() == trimmed.ToLower(), ct);
        if (!exists)
        {
            db.EnvironmentProfiles.Add(new EnvironmentProfile
            {
                Id = Guid.NewGuid(),
                Key = trimmed,
                Name = trimmed,
                Description = "导入配置时自动补建的运行环境",
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            });
            await db.SaveChangesAsync(ct);
            warnings.Add($"目标库缺少环境 '{trimmed}'，已自动补建默认环境记录。");
        }
    }

    private static TransferModuleStats ComputeStats(string module, bool selected, int total, int matched, bool overwrite) =>
        new()
        {
            Module = module,
            Selected = selected,
            TotalInBundle = total,
            ToCreate = selected ? Math.Max(0, total - matched) : 0,
            ToOverwrite = selected && overwrite ? matched : 0,
            ToSkip = selected && !overwrite ? matched : 0
        };

    private static string GenerateRandomInitialPassword()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%";
        Span<char> buffer = stackalloc char[16];
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
        }

        return new string(buffer);
    }
}
