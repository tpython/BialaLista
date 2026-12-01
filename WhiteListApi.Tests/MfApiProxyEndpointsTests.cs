namespace WhiteListApi.Tests;

using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using WhiteListApi.Configuration;
using WhiteListApi.Core;
using WhiteListApi.Endpoints;
using WhiteListApi.Services;

public sealed class MfApiProxyEndpointsTests
{
    private const string Date = "2026-11-30";

    [Fact]
    public async Task MapsAllSevenOfficialMethodsToExpectedUpstreamPaths()
    {
        var handler = new RecordingHandler();
        var audit = new RecordingAuditSink();
        var budget = new StubBudget(true);
        await using var app = await CreateAppAsync(handler, budget, audit);
        HttpClient client = app.GetTestClient();

        string[] routes =
        [
            $"/api/search/bank-account/94102010260000140201648043?date={Date}",
            $"/api/search/bank-accounts/94102010260000140201648043,61109010140000071219812874?date={Date}",
            $"/api/search/nip/5260250995?date={Date}",
            $"/api/search/nips/5260250995,1234563218?date={Date}",
            $"/api/search/regon/012584144?date={Date}",
            $"/api/search/regons/012584144,015217423?date={Date}",
            "/api2/status/nip/5260250995"
        ];
        string[] expectedUpstreamPaths =
        [
            $"/api/search/bank-account/94102010260000140201648043?date={Date}",
            $"/api/search/bank-accounts/94102010260000140201648043,61109010140000071219812874?date={Date}",
            $"/api/search/nip/5260250995?date={Date}",
            $"/api/search/nips/5260250995,1234563218?date={Date}",
            $"/api/search/regon/012584144?date={Date}",
            $"/api/search/regons/012584144,015217423?date={Date}",
            "/api2/status/nip/5260250995"
        ];

        foreach (string route in routes)
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(route)).StatusCode);

        Assert.Equal(expectedUpstreamPaths, handler.RequestUris.Select(uri => uri.PathAndQuery).ToArray());
        Assert.Equal(7, budget.CallCount);
        Assert.Equal(7, audit.Entries.Count);
        Assert.Equal(
            [MfApiOperation.SearchBankAccount.ToString(), MfApiOperation.SearchBankAccounts.ToString(), MfApiOperation.SearchNip.ToString(), MfApiOperation.SearchNips.ToString(), MfApiOperation.SearchRegon.ToString(), MfApiOperation.SearchRegons.ToString(), MfApiOperation.StatusByNip.ToString()],
            audit.Entries.Select(entry => entry.Operation ?? string.Empty).ToArray());
    }

    [Fact]
    public async Task SupportsApiKeyPathAndConsumesQueryApiKeyLocally()
    {
        var handler = new RecordingHandler();
        var budget = new StubBudget(true);
        await using var app = await CreateAppAsync(handler, budget, new RecordingAuditSink());
        HttpClient client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/k/path-secret/api/search/nip/5260250995?date={Date}&apiKey=query-secret&ignored=drop-me");
        request.Headers.Add("X-Api-Key", "header-secret");

        HttpResponseMessage response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(handler.RequestUris);
        Assert.Equal($"/api/search/nip/5260250995?date={Date}", handler.RequestUris[0].PathAndQuery);
        Assert.DoesNotContain("apiKey", handler.RequestUris[0].Query, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ignored", handler.RequestUris[0].Query, StringComparison.OrdinalIgnoreCase);
        Assert.False(handler.HadApiKeyHeader[0]);
        Assert.DoesNotContain("path-secret", handler.RequestUris[0].ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("query-secret", handler.RequestUris[0].ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("header-secret", handler.RequestUris[0].ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ModernRouteRequiresConfiguredKeyBeforeCallingMf()
    {
        var handler = new RecordingHandler();
        var budget = new StubBudget(true);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IMfApiRequestBudget>(budget);
        builder.Services.AddSingleton<IClientQuotaStore>(new InMemoryMfApiRequestBudgetStore());
        builder.Services.AddSingleton<IReadOnlyDictionary<string, int>>(
            new Dictionary<string, int>(StringComparer.Ordinal) { ["configured-key"] = 100 });
        builder.Services.AddSingleton<IAuditLogSink>(new RecordingAuditSink());
        builder.Services.AddSingleton(new MfApiProxyOptions());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHttpClient("MfApi", client => client.BaseAddress = new Uri("https://mf.test/"))
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        builder.Services.AddSingleton<MfApiProxyService>();

        await using WebApplication app = builder.Build();
        app.UseRouting();
        app.UseMiddleware<ClientQuotaMiddleware>();
        app.MapMfApiProxyEndpoints();
        await app.StartAsync();
        HttpClient client = app.GetTestClient();

        HttpResponseMessage missingKey = await client.GetAsync($"/api/search/nip/5260250995?date={Date}");
        Assert.Equal(HttpStatusCode.Unauthorized, missingKey.StatusCode);
        Assert.Empty(handler.RequestUris);
        Assert.Equal(0, budget.CallCount);

        HttpResponseMessage configuredKey = await client.GetAsync(
            $"/api/search/nip/5260250995?date={Date}&apiKey=configured-key");
        Assert.Equal(HttpStatusCode.OK, configuredKey.StatusCode);
        Assert.Single(handler.RequestUris);
        Assert.Equal(1, budget.CallCount);
    }

    [Fact]
    public async Task ForwardsMalformedBatchAndPreservesMfPerItemErrorBody()
    {
        const string body = "{\"result\":{\"entries\":[{\"identifier\":\"5260250994\",\"error\":{\"code\":\"WL-115\"}}]}}";
        var handler = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }));
        var audit = new RecordingAuditSink();
        await using var app = await CreateAppAsync(handler, new StubBudget(true), audit);
        HttpClient client = app.GetTestClient();

        using HttpResponseMessage response = await client.GetAsync(
            $"/api/search/nips/5260250995,5260250994?date={Date}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(body, await response.Content.ReadAsStringAsync());
        Assert.Equal($"/api/search/nips/5260250995,5260250994?date={Date}", handler.RequestUris.Single().PathAndQuery);
    }

    [Fact]
    public async Task InvalidIdentifierIsForwardedSoMfErrorContractIsPreserved()
    {
        var handler = new RecordingHandler();
        var budget = new StubBudget(true);
        await using var app = await CreateAppAsync(handler, budget, new RecordingAuditSink());
        HttpClient client = app.GetTestClient();

        HttpResponseMessage response = await client.GetAsync($"/api/search/nip/5260250994?date={Date}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("/api/search/nip/5260250994?date=" + Date, handler.RequestUris.Single().PathAndQuery);
        Assert.Equal(1, budget.CallCount);
    }

    private static async Task<WebApplication> CreateAppAsync(RecordingHandler handler, StubBudget budget, RecordingAuditSink audit)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IMfApiRequestBudget>(budget);
        builder.Services.AddSingleton<IAuditLogSink>(audit);
        builder.Services.AddSingleton(new MfApiProxyOptions());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHttpClient("MfApi", client => client.BaseAddress = new Uri("https://mf.test/"))
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        builder.Services.AddSingleton<MfApiProxyService>();

        WebApplication app = builder.Build();
        app.MapMfApiProxyEndpoints();
        await app.StartAsync();
        return app;
    }

    private sealed class StubBudget(bool allowed) : IMfApiRequestBudget
    {
        public int CallCount { get; private set; }
        public ValueTask<bool> TryAcquireAsync(MfApiRequestCategory category, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            CallCount++;
            return ValueTask.FromResult(allowed);
        }
    }

    private sealed class RecordingAuditSink : IAuditLogSink
    {
        public List<AuditLogEntry> Entries { get; } = [];
        public bool TryEnqueue(AuditLogEntry entry)
        {
            Entries.Add(entry);
            return true;
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;

        public RecordingHandler()
            : this((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            }))
        {
        }

        public RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
            => _send = send;

        public List<Uri> RequestUris { get; } = [];
        public List<bool> HadApiKeyHeader { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri!);
            HadApiKeyHeader.Add(request.Headers.Contains("X-Api-Key"));
            return _send(request, cancellationToken);
        }
    }
}
