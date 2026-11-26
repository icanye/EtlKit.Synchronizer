using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using EtlKit.Synchronizer.Api.Endpoints;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Engine.DependencyInjection;
using EtlKit.Synchronizer.Infrastructure.DependencyInjection;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using EtlKit.Synchronizer.Infrastructure.Security;
using Microsoft.AspNetCore.Diagnostics;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddProblemDetails();

string[] configuredOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:5173", "http://127.0.0.1:5173"];

builder.Services.AddCors(options =>
{
    options.AddPolicy("FrontendCors", policy =>
    {
        policy.WithOrigins(configuredOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

builder.Services.AddSynchronizerEngine();
builder.Services.AddSynchronizerInfrastructure(builder.Configuration);
builder.Services.AddOpenApi("v1");

var app = builder.Build();

// 全局异常兜底中间件：统一输出符合 RFC 9457 的 ProblemDetails，并剔除潜在敏感片段，严禁向客户端暴露原始堆栈或明文密码。
app.UseExceptionHandler(exceptionApp =>
{
    exceptionApp.Run(async context =>
    {
        Exception? exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        int statusCode = exception switch
        {
            BadHttpRequestException or ArgumentException or FormatException => StatusCodes.Status400BadRequest,
            KeyNotFoundException => StatusCodes.Status404NotFound,
            TimeoutException => StatusCodes.Status504GatewayTimeout,
            DbException or HttpRequestException => StatusCodes.Status502BadGateway,
            _ => StatusCodes.Status500InternalServerError
        };

        string title = statusCode switch
        {
            StatusCodes.Status400BadRequest => "Bad Request",
            StatusCodes.Status404NotFound => "Resource Not Found",
            StatusCodes.Status502BadGateway => "Upstream Database Error",
            StatusCodes.Status504GatewayTimeout => "Upstream Database Timeout",
            _ => "Internal Server Error"
        };

        string? safeDetail = statusCode == StatusCodes.Status500InternalServerError
            ? "An unexpected internal error occurred."
            : SecretRedactor.Redact(exception?.Message, 1024);

        await Results.Problem(
            statusCode: statusCode,
            title: title,
            detail: safeDetail).ExecuteAsync(context);
    });
});

app.UseCors("FrontendCors");

// 启动时初始化嵌入式 SQLite 元数据库（开启 WAL、清理上次异常停机悬挂任务、注入默认 Dev/Test/Prod 环境）。
await app.Services.GetRequiredService<SynchronizerDatabaseInitializer>().InitializeAsync();

app.MapOpenApi("/openapi/{documentName}.json");
app.MapScalarApiReference(options =>
{
    options
        .WithTitle("EtlKit.Synchronizer OpenAPI v1")
        .WithOpenApiRoutePattern("/openapi/{documentName}.json");
});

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
