using EtlKit.Synchronizer.Api.Contracts;
using EtlKit.Synchronizer.Api.Mapping;
using EtlKit.Synchronizer.Api.Security;
using EtlKit.Synchronizer.Core.Abstractions;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace EtlKit.Synchronizer.Api.Endpoints;

/// <summary>
/// 同步运行历史分页查询、单次运行实时进度监控与协作式取消（<c>/api/runs</c>）OpenAPI 端点注册器。
/// </summary>
public static class RunEndpoints
{
    /// <summary>
    /// 注册运行历史列表、单次运行子表详情与实时取消信号端点。
    /// </summary>
    /// <param name="app">端点路由构建器。</param>
    /// <returns>运行记录路由组构建器。</returns>
    public static RouteGroupBuilder MapRunEndpoints(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder group = app.MapGroup("/api/runs")
            .WithTags("Runs");

        group.MapGet("/", GetRunsAsync)
            .WithSummary("分页查询同步运行历史记录（支持按作业 ID 与运行状态筛选）")
            .Produces<PagedRunsResponse>(StatusCodes.Status200OK);

        group.MapGet("/{runId:guid}", GetRunByIdAsync)
            .WithSummary("查询单次运行的汇总指标及各子表实时读写行数、心跳与脱敏诊断详情")
            .Produces<SyncRunDetailResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{runId:guid}/cancel", CancelRunAsync)
            .RequireAuthorization(AuthPolicies.RequireOperator)
            .WithSummary("向排队或执行中的同步运行实例发送协作式取消信号")
            .Produces<CancelRunResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return group;
    }

    private static async Task<IResult> GetRunsAsync(
        Guid? jobId,
        SyncRunStatus? status,
        int? page,
        int? pageSize,
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        if (status.HasValue && !Enum.IsDefined(status.Value))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid status filter",
                detail: $"Status value '{status.Value}' is not a valid SyncRunStatus.");
        }

        int effectivePage = Math.Max(1, page ?? 1);
        int effectivePageSize = Math.Clamp(pageSize ?? 20, 1, 200);

        IQueryable<SyncRun> query = db.SyncRuns.AsNoTracking();
        if (jobId.HasValue && jobId.Value != Guid.Empty)
        {
            query = query.Where(r => r.SyncJobId == jobId.Value);
        }

        if (status.HasValue)
        {
            query = query.Where(r => r.Status == status.Value);
        }

        int totalCount = await query.CountAsync(ct);

        // 防 32 位整型溢出原因：大页码（如 page=20000000, pageSize=200）若以 int 相乘会溢出为负值，导致 SQLite OFFSET 退化为 0 误返首页数据。
        long offset = (long)(effectivePage - 1) * effectivePageSize;
        List<SyncRun> items = offset >= totalCount
            ? []
            : await query
                .OrderByDescending(r => r.CreatedAtUtc)
                .Skip((int)offset)
                .Take(effectivePageSize)
                .ToListAsync(ct);

        return Results.Ok(new PagedRunsResponse
        {
            Items = items.Select(ApiDtoMapper.ToSummaryResponse).ToList(),
            TotalCount = totalCount,
            Page = effectivePage,
            PageSize = effectivePageSize
        });
    }

    private static async Task<IResult> GetRunByIdAsync(
        Guid runId,
        SynchronizerDbContext db,
        CancellationToken ct)
    {
        SyncRun? run = await db.SyncRuns
            .AsNoTracking()
            .Include(r => r.TableLogs)
            .FirstOrDefaultAsync(r => r.Id == runId, ct);

        if (run is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "SyncRun not found",
                detail: $"SyncRun '{runId}' does not exist.");
        }

        return Results.Ok(ApiDtoMapper.ToDetailResponse(run));
    }

    private static async Task<IResult> CancelRunAsync(
        Guid runId,
        SynchronizerDbContext db,
        ISyncJobOrchestrator orchestrator,
        CancellationToken ct)
    {
        bool exists = await db.SyncRuns.AsNoTracking().AnyAsync(r => r.Id == runId, ct);
        if (!exists)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "SyncRun not found",
                detail: $"SyncRun '{runId}' does not exist.");
        }

        bool signaled = await orchestrator.CancelRunAsync(runId, ct);
        SyncRunStatus currentStatus = await db.SyncRuns
            .AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => r.Status)
            .FirstOrDefaultAsync(ct);

        return Results.Ok(new CancelRunResponse
        {
            RunId = runId,
            CancelSignaled = signaled,
            Status = currentStatus
        });
    }
}
