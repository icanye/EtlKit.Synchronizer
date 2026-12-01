using System.Security.Claims;
using System.Security.Cryptography;
using EtlKit.Synchronizer.Api.Security;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Transfer;

namespace EtlKit.Synchronizer.Api.Endpoints;

/// <summary>
/// 全局配置导入导出（<c>/api/transfer</c>）OpenAPI 端点注册器（仅限系统管理员 <c>RequireAdmin</c>，严格仅使用 <c>POST</c>）。
/// </summary>
public static class TransferEndpoints
{
    /// <summary>注册全局导出、导入预检与原子导入三个管理员专属端点。</summary>
    public static RouteGroupBuilder MapTransferEndpoints(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder group = app.MapGroup("/api/transfer")
            .WithTags("Transfer")
            .RequireAuthorization(AuthPolicies.RequireAdmin);

        group.MapPost("/export", ExportAsync)
            .WithSummary("按勾选模块导出全局配置包 JSON（支持无密码脱敏或口令整包二次加密，绝不含登录会话）")
            .Produces<TransferBundle>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapPost("/preview", PreviewImportAsync)
            .WithSummary("预检全局配置导入包（向后兼容校验、口令解密校验及各模块新增/覆盖/跳过统计，不落库）")
            .Produces<TransferPreviewResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapPost("/import", ExecuteImportAsync)
            .WithSummary("在单事务内按勾选模块执行全局配置导入（保持原 GUID，所有导入作业强制置为未启用）")
            .Produces<TransferImportResultResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        return group;
    }

    private static async Task<IResult> ExportAsync(
        TransferExportRequest request,
        ClaimsPrincipal principal,
        IResourceAccessGuard accessGuard,
        GlobalTransferService transferService,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        try
        {
            TransferBundle bundle = await transferService.ExportAsync(request, user.Username, ct);
            return Results.Ok(bundle);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "导出配置参数无效",
                detail: ex.Message);
        }
    }

    private static async Task<IResult> PreviewImportAsync(
        TransferImportRequest request,
        GlobalTransferService transferService,
        CancellationToken ct)
    {
        TransferPreviewResponse preview = await transferService.PreviewImportAsync(request, ct);
        return Results.Ok(preview);
    }

    private static async Task<IResult> ExecuteImportAsync(
        TransferImportRequest request,
        ClaimsPrincipal principal,
        IResourceAccessGuard accessGuard,
        GlobalTransferService transferService,
        CancellationToken ct)
    {
        CurrentUserContext user = accessGuard.ResolveCurrentUser(principal);
        try
        {
            TransferImportResultResponse result = await transferService.ExecuteImportAsync(request, user.UserId, ct);
            return Results.Ok(result);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or InvalidOperationException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "全局配置导入失败",
                detail: ex.Message);
        }
    }
}
