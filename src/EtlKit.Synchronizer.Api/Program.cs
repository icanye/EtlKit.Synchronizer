using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Api.Endpoints;
using EtlKit.Synchronizer.Api.OpenApi;
using EtlKit.Synchronizer.Api.Security;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Engine.DependencyInjection;
using EtlKit.Synchronizer.Infrastructure.DependencyInjection;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi.Models;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

// 支持通过启动参数 `--reset-bootstrap` 安全重置元数据库引导配置（仅删除 bootstrap.json，保留 App_Data/keys 密钥环），
// 方便本地开发或服务器迁移时快速重新进入首次安装向导，而不必手动查找工作目录下的 App_Data 文件。
if (args.Any(a => string.Equals(a, "--reset-bootstrap", StringComparison.OrdinalIgnoreCase)))
{
    var resetStore = new MetadataBootstrapStore(builder.Configuration);
    if (resetStore.Delete())
    {
        Console.WriteLine($"[Bootstrap] 已按 --reset-bootstrap 删除引导配置文件：{Path.GetFullPath(resetStore.BootstrapFilePath!)}（已保留 App_Data/keys 密钥环）。");
    }
}

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddProblemDetails();

// 开启 Minimal API 参数绑定异常抛出，使非法查询枚举、格式错误的 JSON 等统一由全局异常处理中间件输出 RFC 9457 ProblemDetails。
builder.Services.Configure<RouteHandlerOptions>(options =>
{
    options.ThrowOnBadRequest = true;
});

// 支持通过 appsettings.json 数组（Cors:AllowedOrigins）或逗号分隔环境变量配置允许的跨域来源；
// 未配置、留空或包含 "*" 时允许所有域名跨域访问（系统采用显式 Bearer Token 鉴权、不依赖 Cookie，故安全支持 AllowAnyOrigin）。
string[]? configuredOriginsArray = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
string? configuredOriginsRaw = builder.Configuration["Cors:AllowedOrigins"];
string[] configuredOrigins = configuredOriginsArray is { Length: > 0 }
    ? configuredOriginsArray
        .Where(origin => !string.IsNullOrWhiteSpace(origin))
        .Select(origin => origin.Trim())
        .ToArray()
    : !string.IsNullOrWhiteSpace(configuredOriginsRaw)
        ? configuredOriginsRaw
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        : ["*"];

bool allowAnyOrigin = configuredOrigins.Length == 0 ||
    configuredOrigins.Any(origin => string.Equals(origin, "*", StringComparison.Ordinal));

builder.Services.AddCors(options =>
{
    options.AddPolicy("FrontendCors", policy =>
    {
        // 全站接口严格限定仅使用 GET / POST（外加浏览器 CORS 预检 OPTIONS），避免企业防火墙拦截 PUT/PATCH/DELETE。
        if (allowAnyOrigin)
        {
            policy.AllowAnyOrigin();
        }
        else
        {
            policy.WithOrigins(configuredOrigins);
        }

        policy.AllowAnyHeader()
            .WithMethods("GET", "POST", "OPTIONS");
    });
});

// 默认拒绝（Default-Deny）原生认证与 RBAC 授权配置：全站端点除显式 AllowAnonymous 外一律要求有效 Bearer 会话。
builder.Services
    .AddAuthentication(AuthPolicies.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, BearerTokenAuthenticationHandler>(AuthPolicies.SchemeName, _ => { });

builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder(AuthPolicies.SchemeName)
        .RequireAuthenticatedUser()
        .Build();

    options.AddPolicy(AuthPolicies.RequireAdmin, policy =>
        policy.AddAuthenticationSchemes(AuthPolicies.SchemeName)
            .RequireRole(nameof(UserRole.Admin)));

    options.AddPolicy(AuthPolicies.RequireOperator, policy =>
        policy.AddAuthenticationSchemes(AuthPolicies.SchemeName)
            .RequireRole(nameof(UserRole.Admin), nameof(UserRole.Operator)));
});

builder.Services.AddSynchronizerEngine();
builder.Services.AddSynchronizerInfrastructure(builder.Configuration);
builder.Services.AddSingleton<IResourceAccessGuard, ResourceAccessGuard>();
builder.Services.AddOpenApi("v1", options =>
{
    // 为默认 OpenAPI v1 文档补充可读的中文标题、简介以及 Bearer HTTP 认证方案，方便在 Scalar 中一键填 Token 调试。
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "EtlKit.Synchronizer OpenAPI v1";
        document.Info.Version = "v1";
        document.Info.Description = "基于 EtlKit 2.1.0 与纯原生 Microsoft DI 的 5×5 异构数据库同步后端接口（SQL Server / MySQL / Apache Doris / Oracle / PostgreSQL），全站默认启用原生不透明 Bearer Token 认证与三角色 RBAC 授权。";

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, OpenApiSecurityScheme>();
        document.Components.SecuritySchemes[AuthPolicies.SchemeName] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "Opaque",
            In = ParameterLocation.Header,
            Name = "Authorization",
            Description = "请先调用 POST /api/auth/login（或首次部署调用 POST /api/auth/setup）获取 accessToken，并填入此处。"
        };

        return Task.CompletedTask;
    });

    // 修复 .NET 9 Microsoft.AspNetCore.OpenApi 在同一 DTO 中多次声明相同元素类型集合（sourceDataSources / targetDataSources）时，
    // 第二个集合属性 targetDataSources.items 退化为空对象 {}（导致 openapi-typescript 生成 unknown[]）的框架缺陷：
    // 保留首个属性 sourceDataSources 原样触发 JobDataSourceRefResponse 提升至 components.schemas，仅修正 targetDataSources 的 items 引用。
    // 注入项目编译生成的 XML 文档注释（EtlKit.Synchronizer.*.xml），使 Scalar 模型与枚举值完整展示中文说明。
    options.AddSchemaTransformer(new XmlDocSchemaTransformer());

    options.AddSchemaTransformer((schema, context, _) =>
    {
        if (string.Equals(context.JsonPropertyInfo?.Name, "targetDataSources", StringComparison.Ordinal) &&
            string.Equals(schema.Type, "array", StringComparison.OrdinalIgnoreCase))
        {
            schema.Items = new OpenApiSchema
            {
                Reference = new OpenApiReference
                {
                    Id = nameof(JobDataSourceRefResponse),
                    Type = ReferenceType.Schema
                }
            };
        }

        return Task.CompletedTask;
    });

    // 统一调整每个端点的 OpenAPI 标题格式为“接口路径 · 中文注释”，同时保留完整中文说明在 Description 中，
    // 并为所有未声明 AllowAnonymous 的端点附加 Bearer SecurityRequirement。
    options.AddOperationTransformer((operation, context, _) =>
    {
        string trimmedPath = (context.Description.RelativePath ?? string.Empty).Trim('/');
        string routePath = string.IsNullOrEmpty(trimmedPath) ? "/" : "/" + trimmedPath;
        string? originalSummary = operation.Summary?.Trim();

        if (!string.IsNullOrWhiteSpace(originalSummary))
        {
            if (string.IsNullOrWhiteSpace(operation.Description))
            {
                operation.Description = originalSummary;
            }
            else if (!operation.Description.Contains(originalSummary, StringComparison.Ordinal))
            {
                operation.Description = $"{originalSummary}\n\n{operation.Description}";
            }

            if (!originalSummary.StartsWith(routePath, StringComparison.OrdinalIgnoreCase))
            {
                operation.Summary = $"{routePath} · {originalSummary}";
            }
        }
        else
        {
            operation.Summary = routePath;
        }

        bool allowAnonymous = context.Description.ActionDescriptor.EndpointMetadata
            .OfType<IAllowAnonymous>()
            .Any();

        if (!allowAnonymous)
        {
            operation.Security ??= [];
            operation.Security.Add(new OpenApiSecurityRequirement
            {
                [new OpenApiSecurityScheme
                {
                    Reference = new OpenApiReference
                    {
                        Type = ReferenceType.SecurityScheme,
                        Id = AuthPolicies.SchemeName
                    }
                }] = []
            });
        }

        return Task.CompletedTask;
    });
});

var app = builder.Build();

// 全局异常兜底中间件：统一输出符合 RFC 9457 的 ProblemDetails，并剔除潜在敏感片段，严禁向客户端暴露原始堆栈或明文密码。
app.UseExceptionHandler(exceptionApp =>
{
    exceptionApp.Run(async context =>
    {
        Exception? exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        bool isConstraintConflict = exception is DbUpdateException dbUpdateEx &&
            MetadataConnectionStringBuilder.IsConstraintConflict(dbUpdateEx);

        int statusCode = exception switch
        {
            BadHttpRequestException or JsonException or ArgumentException or FormatException or OverflowException => StatusCodes.Status400BadRequest,
            KeyNotFoundException => StatusCodes.Status404NotFound,
            _ when isConstraintConflict => StatusCodes.Status409Conflict,
            CredentialDecryptionException or CryptographicException => StatusCodes.Status422UnprocessableEntity,
            TimeoutException => StatusCodes.Status504GatewayTimeout,
            DbException or HttpRequestException => StatusCodes.Status502BadGateway,
            _ => StatusCodes.Status500InternalServerError
        };

        string title = statusCode switch
        {
            StatusCodes.Status400BadRequest => "Bad Request",
            StatusCodes.Status404NotFound => "Resource Not Found",
            StatusCodes.Status409Conflict => "Database Constraint Conflict",
            StatusCodes.Status422UnprocessableEntity => "Credential Decryption Failed",
            StatusCodes.Status502BadGateway => "Upstream Database Error",
            StatusCodes.Status504GatewayTimeout => "Upstream Database Timeout",
            _ => "Internal Server Error"
        };

        string? safeDetail = statusCode switch
        {
            StatusCodes.Status500InternalServerError => "An unexpected internal error occurred.",
            StatusCodes.Status409Conflict => "The requested operation conflicts with an existing unique or foreign key constraint.",
            StatusCodes.Status422UnprocessableEntity => CredentialDecryptionException.DefaultGuidanceMessage,
            _ => SecretRedactor.Redact(exception?.Message, 1024)
        };

        await Results.Problem(
            statusCode: statusCode,
            title: title,
            detail: safeDetail).ExecuteAsync(context);
    });
});

// 启用状态码页中间件，使框架产生的空体 400/404/405/415 响应自动转换为标准 application/problem+json。
app.UseStatusCodePages();

// 当统一容器镜像或发布目录中存在前端构建产物 wwwroot/index.html 时，优先在认证中间件之前放行静态资源，
// 确保 Vue 3 SPA 静态文件可匿名加载，而所有 /api/** 端点继续受全局 FallbackPolicy 严格鉴权保护。
string spaIndexPath = Path.Combine(
    string.IsNullOrWhiteSpace(app.Environment.WebRootPath)
        ? Path.Combine(app.Environment.ContentRootPath, "wwwroot")
        : app.Environment.WebRootPath,
    "index.html");
bool hasEmbeddedSpa = File.Exists(spaIndexPath);
if (hasEmbeddedSpa)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
}

app.UseCors("FrontendCors");
app.UseAuthentication();
app.UseAuthorization();

// 启动时初始化平台元数据库（按 bootstrap.json 或配置激活 5 种关系型元数据库之一，补建表结构、清理悬挂任务并注入默认环境）。
await app.Services.GetRequiredService<SynchronizerDatabaseInitializer>().InitializeAsync();

// 启动日志显式打印元数据库引导文件与密钥环的绝对路径，避免开发者误删 bin/ 却找不到真实 App_Data 持久化位置。
{
    var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("EtlKit.Synchronizer.Bootstrap");
    var bootstrapStore = app.Services.GetRequiredService<MetadataBootstrapStore>();
    var dbFactory = app.Services.GetRequiredService<DynamicSynchronizerDbContextFactory>();
    string keysPath = Path.GetFullPath(builder.Configuration["Synchronizer:DataProtectionKeysPath"] ?? Path.Combine("App_Data", "keys"));
    string bootstrapDisplay = string.IsNullOrWhiteSpace(bootstrapStore.BootstrapFilePath)
        ? "(memory)"
        : Path.GetFullPath(bootstrapStore.BootstrapFilePath);
    startupLogger.LogInformation(
        "元数据库就绪: Provider={Provider}, BootstrapFile={BootstrapFile} (Exists={Exists}), KeysDir={KeysDir}",
        dbFactory.CurrentProvider,
        bootstrapDisplay,
        bootstrapStore.HasPersistedBootstrapFile,
        keysPath);
}

app.MapOpenApi("/openapi/{documentName}.json").AllowAnonymous();
// 默认开启 Scalar 交互式 API 预览界面，显式注册 v1 为默认文档、默认展开所有分组并适度加宽侧边栏，
// 让“接口路径 · 中文注释”的层级在导航栏中清晰醒目。
app.MapScalarApiReference(options =>
{
    options
        .WithTitle("EtlKit.Synchronizer OpenAPI v1")
        .WithOpenApiRoutePattern("/openapi/{documentName}.json")
        .AddDocument("v1", "EtlKit.Synchronizer OpenAPI v1", "/openapi/v1.json", isDefault: true)
        .ExpandAllTags()
        .WithCustomCss(":root { --scalar-sidebar-width: 360px; }")
        .WithLocalization(new ScalarLocalizationOptions { Locale = "zh-CN" });
}).AllowAnonymous();

// 未内嵌前端静态产物（纯后端开发或集成测试宿主）时，根路径重定向至 Scalar 调试台；
// 内嵌了 wwwroot/index.html 时，根路径由静态默认页与 SPA History 回退直接承载前端控制台。
if (!hasEmbeddedSpa)
{
    app.MapGet("/", () => Results.Redirect("/scalar/v1")).AllowAnonymous().ExcludeFromDescription();
}

app.MapGet("/swagger", () => Results.Redirect("/scalar/v1")).AllowAnonymous().ExcludeFromDescription();

app.MapGet("/health", (ISyncJobOrchestrator orchestrator) => Results.Ok(new
{
    status = "Healthy",
    timestampUtc = DateTime.UtcNow,
    activeRuns = orchestrator.GetActiveRunIds().Count
}))
.AllowAnonymous()
.WithTags("Health")
.WithSummary("检查同步服务健康状态与当前活跃运行数");

app.MapAuthEndpoints();
app.MapUserEndpoints();
app.MapEnvironmentEndpoints();
app.MapDataSourceEndpoints();
app.MapSchemaEndpoints();
app.MapJobEndpoints();
app.MapRunEndpoints();
app.MapTransferEndpoints();

if (hasEmbeddedSpa)
{
    // 为 Vue Router History 模式提供客户端路由回退（如刷新 /login、/jobs、/datasources）；
    // 对未知的 /api、/openapi、/scalar、/health 路径保持严格 404 ProblemDetails，绝不误返 HTML。
    app.MapFallback(async context =>
    {
        if (context.Request.Path.StartsWithSegments("/api") ||
            context.Request.Path.StartsWithSegments("/openapi") ||
            context.Request.Path.StartsWithSegments("/scalar") ||
            context.Request.Path.StartsWithSegments("/health"))
        {
            await Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Resource Not Found",
                detail: $"Endpoint '{context.Request.Path}' was not found.").ExecuteAsync(context);
            return;
        }

        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache";
        await context.Response.SendFileAsync(spaIndexPath, context.RequestAborted);
    }).AllowAnonymous();
}

app.Run();

/// <summary>
/// 暴露给 <c>WebApplicationFactory&lt;Program&gt;</c> 集成测试宿主的程序入口定义。
/// </summary>
public partial class Program;
