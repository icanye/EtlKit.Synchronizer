using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Api.Endpoints;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Engine.DependencyInjection;
using EtlKit.Synchronizer.Infrastructure.DependencyInjection;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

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

string[] configuredOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:5173", "http://127.0.0.1:5173"];

builder.Services.AddCors(options =>
{
    options.AddPolicy("FrontendCors", policy =>
    {
        // 全站接口严格限定仅使用 GET / POST（外加浏览器 CORS 预检 OPTIONS），避免企业防火墙拦截 PUT/PATCH/DELETE。
        policy.WithOrigins(configuredOrigins)
            .AllowAnyHeader()
            .WithMethods("GET", "POST", "OPTIONS");
    });
});

builder.Services.AddSynchronizerEngine();
builder.Services.AddSynchronizerInfrastructure(builder.Configuration);
builder.Services.AddOpenApi("v1", options =>
{
    // 为默认 OpenAPI v1 文档补充可读的中文标题与简介，方便在 Scalar 预览页直接识别服务能力。
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "EtlKit.Synchronizer OpenAPI v1";
        document.Info.Version = "v1";
        document.Info.Description = "基于 EtlKit 2.1.0 与纯原生 Microsoft DI 的 5×5 异构数据库同步后端接口（SQL Server / MySQL / Apache Doris / Oracle / PostgreSQL）。";
        return Task.CompletedTask;
    });

    // 统一调整每个端点的 OpenAPI 标题格式为“接口路径 · 中文注释”，同时保留完整中文说明在 Description 中，
    // 这样在 Scalar 左侧导航栏与搜索框中始终优先展示接口路径名，其次再展示中文功能注释。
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
            dbUpdateEx.InnerException is SqliteException { SqliteErrorCode: 19 };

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

app.UseCors("FrontendCors");

// 启动时初始化嵌入式 SQLite 元数据库（开启 WAL、清理上次异常停机悬挂任务、注入默认 Dev/Test/Prod 环境）。
await app.Services.GetRequiredService<SynchronizerDatabaseInitializer>().InitializeAsync();

app.MapOpenApi("/openapi/{documentName}.json");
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
        .WithLocalization( new ScalarLocalizationOptions() { Locale="zh-CN"} ); ;
});

// 根路径与 /swagger 兼容路径默认重定向至 Scalar API 预览页，避免直接打开服务根地址时出现 404。
app.MapGet("/", () => Results.Redirect("/scalar/v1")).ExcludeFromDescription();
app.MapGet("/swagger", () => Results.Redirect("/scalar/v1")).ExcludeFromDescription();

app.MapGet("/health", (ISyncJobOrchestrator orchestrator) => Results.Ok(new
{
    status = "Healthy",
    timestampUtc = DateTime.UtcNow,
    activeRuns = orchestrator.GetActiveRunIds().Count
}))
.WithTags("Health")
.WithSummary("检查同步服务健康状态与当前活跃运行数");

app.MapEnvironmentEndpoints();
app.MapDataSourceEndpoints();
app.MapSchemaEndpoints();
app.MapJobEndpoints();
app.MapRunEndpoints();

app.Run();

/// <summary>
/// 暴露给 <c>WebApplicationFactory&lt;Program&gt;</c> 集成测试宿主的程序入口定义。
/// </summary>
public partial class Program;
