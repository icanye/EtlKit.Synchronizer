using System.Net;
using System.Text;
using System.Text.Json;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Expressions;
using EtlKit.Synchronizer.Core.Models;
using EtlKit.Synchronizer.Core.Security;
using EtlKit.Synchronizer.Engine.Adapters.HttpApi;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EtlKit.Synchronizer.Tests;

/// <summary>
/// HTTP/REST API 同步能力全链路单元测试：
/// 覆盖参数化 URL 占位符与 JS/TS 函数求值、同步前认证接口与默认认证头注入、
/// 5 种分页遍历、深度节点路径映射、二维数组一维化展平及 SSRF/CRLF 安全防线。
/// </summary>
public sealed class HttpApiSyncTests
{
    [Fact]
    public void ApiExpressionEvaluator_ResolvesTextAndJsTsDateFunctions()
    {
        var fixedClock = new DateTimeOffset(2026, 11, 30, 14, 30, 45, TimeSpan.FromHours(8));
        var baseVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ENV_TENANT"] = "acme",
            ["watermark"] = "2026-11-29T00:00:00Z"
        };

        var userParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["region"] = "cn-shanghai",
            ["today"] = "DateNow('yyyy-MM-dd')",
            ["utcNow"] = "DateUTCNow('yyyy-MM-ddTHH:mm:ssZ')",
            ["startDate"] = "DateAddDays(-7, 'yyyy-MM-dd')",
            ["ts"] = "Timestamp()",
            ["tsMs"] = "TimestampMs()",
            ["wm"] = "Watermark('2026-01-01')"
        };

        Dictionary<string, string> resolved = ApiExpressionEvaluator.ResolveParameters(userParams, baseVars, fixedClock);
        string url = ApiExpressionEvaluator.EvaluateTemplate(
            "/v1/orders?tenant=${ENV_TENANT}&region=${region}&today=${today}&utc=${utcNow}&start=${startDate}&ts=${ts}&tsMs=${tsMs}&wm=${wm}",
            resolved,
            fixedClock);

        Assert.Contains("tenant=acme", url);
        Assert.Contains("region=cn-shanghai", url);
        Assert.Contains("today=2026-11-30", url);
        Assert.Contains("utc=2026-11-30T06:30:45Z", url);
        Assert.Contains("start=2026-11-23", url);
        Assert.Contains($"ts={fixedClock.ToUnixTimeSeconds()}", url);
        Assert.Contains($"tsMs={fixedClock.ToUnixTimeMilliseconds()}", url);
        Assert.Contains("wm=2026-11-29T00:00:00Z", url);
    }

    [Fact]
    public void ApiExpressionEvaluator_RejectsUnknownFunctionName()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            ApiExpressionEvaluator.EvaluateTemplate("/test?x=${EvalArbitraryCode('1+1')}"));

        Assert.Contains("不支持的 API 占位符函数", ex.Message);
    }

    [Fact]
    public void JsonRecordFlattener_ExtractsDeepNestedPath_ToTargetColumns()
    {
        const string json = """
            {
              "code": 0,
              "level1": {
                "level2": {
                  "level3": [
                    {
                      "id": 101,
                      "customer": { "profile": { "name": "Alice", "tier": "VIP" } },
                      "amount": 199.50
                    },
                    {
                      "id": 102,
                      "customer": { "profile": { "name": "Bob", "tier": "STD" } },
                      "amount": 49.00
                    }
                  ]
                }
              }
            }
            """;

        var config = new HttpApiSourceConfig
        {
            DataPath = "level1.level2.level3",
            FlattenNestedObjects = true,
            ColumnNameSeparator = "_"
        };

        using JsonDocument doc = JsonDocument.Parse(json);
        List<Dictionary<string, object?>> rows = JsonRecordFlattener.ExtractFlattenedRows(doc.RootElement, config, out int rawCount);

        Assert.Equal(2, rawCount);
        Assert.Equal(2, rows.Count);
        Assert.Equal(101L, rows[0]["id"]);
        Assert.Equal("Alice", rows[0]["customer_profile_name"]);
        Assert.Equal("VIP", rows[0]["customer_profile_tier"]);
        Assert.Equal(199.50m, rows[0]["amount"]);

        TableSchema schema = JsonRecordFlattener.InferTableSchema(rows, config, "orders");
        Assert.Equal(CanonicalDataType.Int64, schema.Columns.Single(c => c.Name == "id").CanonicalType);
        Assert.Equal(CanonicalDataType.String, schema.Columns.Single(c => c.Name == "customer_profile_name").CanonicalType);
        Assert.Equal(CanonicalDataType.Decimal, schema.Columns.Single(c => c.Name == "amount").CanonicalType);
    }

    [Fact]
    public void JsonRecordFlattener_UnwindsParentAndChildArray_ToFlatOneDimensionalRows()
    {
        const string json = """
            {
              "data": {
                "orders": [
                  {
                    "orderId": "ORD-001",
                    "buyer": { "name": "Zhang" },
                    "items": [
                      { "sku": "SKU-A", "qty": 2, "price": 10.5 },
                      { "sku": "SKU-B", "qty": 1, "price": 25.0 }
                    ]
                  },
                  {
                    "orderId": "ORD-002",
                    "buyer": { "name": "Li" },
                    "items": []
                  }
                ]
              }
            }
            """;

        var config = new HttpApiSourceConfig
        {
            DataPath = "data.orders",
            UnwindArrayPaths = ["items"],
            PreserveEmptyUnwindParent = true,
            FlattenNestedObjects = true,
            ColumnNameSeparator = "_"
        };

        using JsonDocument doc = JsonDocument.Parse(json);
        List<Dictionary<string, object?>> rows = JsonRecordFlattener.ExtractFlattenedRows(doc.RootElement, config, out int rawCount);

        Assert.Equal(2, rawCount);
        Assert.Equal(3, rows.Count);

        Assert.Equal("ORD-001", rows[0]["orderId"]);
        Assert.Equal("Zhang", rows[0]["buyer_name"]);
        Assert.Equal("SKU-A", rows[0]["items_sku"]);
        Assert.Equal(2L, rows[0]["items_qty"]);

        Assert.Equal("ORD-001", rows[1]["orderId"]);
        Assert.Equal("SKU-B", rows[1]["items_sku"]);

        // 空数组父行按 PreserveEmptyUnwindParent = true 保留
        Assert.Equal("ORD-002", rows[2]["orderId"]);
        Assert.Equal("Li", rows[2]["buyer_name"]);
        Assert.False(rows[2].ContainsKey("items_sku"));
    }

    [Fact]
    public async Task HttpApiSourceReader_ExecutesPreSyncAuth_CustomHeaders_AndPageNumberPagination()
    {
        int authCalls = 0;
        var requestedUrls = new List<string>();
        var capturedAuthHeaders = new List<string?>();
        var capturedCustomHeaders = new List<string?>();

        var handler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("/auth/token", StringComparison.Ordinal))
            {
                authCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"data":{"access_token":"tok_secret_123","tenant":"t_01","expires_in":3600}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            requestedUrls.Add(url);
            capturedAuthHeaders.Add(req.Headers.TryGetValues("Authorization", out var a) ? string.Join(",", a) : null);
            capturedCustomHeaders.Add(req.Headers.TryGetValues("X-Tenant-Id", out var t) ? string.Join(",", t) : null);

            if (url.Contains("page=1", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"result":{"items":[{"id":1,"name":"A"},{"id":2,"name":"B"}]}}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"result":{"items":[{"id":3,"name":"C"}]}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        using var httpClient = new HttpClient(handler);
        var authClient = new HttpApiAuthClient(httpClient, NullLogger<HttpApiAuthClient>.Instance);
        var reader = new HttpApiSourceReader(httpClient, authClient, NullLogger<HttpApiSourceReader>.Instance);
        var schemaProvider = new HttpApiSchemaProvider(httpClient, authClient);

        var sourceCtx = new ResolvedConnectionContext
        {
            DataSourceId = Guid.NewGuid(),
            DataSourceName = "ERP API",
            Engine = DbEngine.HttpApi,
            Host = "https://api.example.com",
            Port = 443,
            Username = "app_client",
            DecryptedPassword = "app_secret",
            Options = new DriverProfileOptions
            {
                UseSsl = true,
                HttpApi = new HttpApiDriverOptions
                {
                    BaseUrl = "https://api.example.com",
                    DefaultHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["X-Tenant-Id"] = "${auth.tenant}"
                    },
                    PreSyncAuth = new HttpApiAuthOptions
                    {
                        Mode = HttpApiAuthMode.PreSyncEndpoint,
                        AuthUrl = "/auth/token",
                        HttpMethod = "POST",
                        BodyTemplate = """{"appId":"${USERNAME}","secret":"${PASSWORD}"}""",
                        TokenJsonPath = "data.access_token",
                        ExtractFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["tenant"] = "data.tenant"
                        },
                        InjectName = "Authorization",
                        InjectValueTemplate = "Bearer ${auth.token}",
                        ExpiresInJsonPath = "data.expires_in"
                    }
                }
            }
        };

        var apiConfig = new HttpApiSourceConfig
        {
            EndpointPath = "/v1/orders?day=${syncDay}",
            Parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["syncDay"] = "DateUTCNow('yyyy-MM-dd')"
            },
            DataPath = "result.items",
            Pagination = new HttpApiPaginationOptions
            {
                Mode = HttpApiPaginationMode.PageNumber,
                StartPage = 1,
                PageSize = 2,
                MaxPages = 10,
                StopWhenLessThanPageSize = true
            }
        };

        ApiSchemaProbeResult probe = await schemaProvider.InspectApiSchemaAsync(sourceCtx, apiConfig, "ods_orders");
        Assert.Equal(2, probe.Schema.Columns.Count);

        var task = new SyncTableTask
        {
            SourceKind = SyncSourceKind.HttpApi,
            SourceApiConfig = apiConfig,
            TargetTable = "ods_orders",
            BatchSize = 2
        };

        var allRows = new List<object?[]>();
        int batchCount = 0;
        await foreach (RowBatch batch in reader.ReadBatchesAsync(sourceCtx, task, probe.Schema))
        {
            batchCount++;
            allRows.AddRange(batch.Rows);
        }

        // TTL 缓存命中：探查 + 分页读取共 1 次认证接口调用
        Assert.Equal(1, authCalls);
        Assert.Equal(2, batchCount);
        Assert.Equal(3, allRows.Count);
        Assert.All(capturedAuthHeaders, h => Assert.Equal("Bearer tok_secret_123", h));
        Assert.All(capturedCustomHeaders, h => Assert.Equal("t_01", h));
        Assert.Contains(requestedUrls, u => u.Contains("page=1", StringComparison.Ordinal) && u.Contains("pageSize=2", StringComparison.Ordinal));
        Assert.Contains(requestedUrls, u => u.Contains("page=2", StringComparison.Ordinal));
    }

    [Fact]
    public void HttpApiUrlGuard_BlocksCloudMetadataSsrfAndHeaderCrlf()
    {
        Assert.Throws<ArgumentException>(() => HttpApiUrlGuard.ValidateAbsoluteUrl("http://169.254.169.254/latest/meta-data/"));
        Assert.Throws<ArgumentException>(() => HttpApiUrlGuard.ValidateAbsoluteUrl("http://metadata.google.internal/computeMetadata/v1/"));
        Assert.Throws<ArgumentException>(() => HttpApiUrlGuard.ValidateAbsoluteUrl("file:///etc/passwd"));
        Assert.Throws<ArgumentException>(() => HttpApiUrlGuard.ValidateHeader("X-Test", "ok\r\nX-Injected: evil"));
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
