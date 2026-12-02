namespace WhiteListApi.Tests;

using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using WhiteListApi.Services;
using Xunit;

public sealed class ClientQuotaMiddlewareTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("unknown-key")]
    public async Task KeyRequiredEndpointRejectsMissingOrUnconfiguredKeys(string? suppliedKey)
    {
        var store = new CountingQuotaStore();
        var quotas = new Dictionary<string, int>(StringComparer.Ordinal) { ["known-key"] = 100 };
        int passedRequests = 0;
        var middleware = new ClientQuotaMiddleware(
            _ => { passedRequests++; return Task.CompletedTask; },
            store,
            quotas,
            TimeProvider.System,
            NullLogger<ClientQuotaMiddleware>.Instance);
        var context = CreateContext("203.0.113.17");
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new ClientApiKeyRequiredMetadata()),
            "modern-api"));
        if (suppliedKey is not null)
            context.Request.QueryString = new QueryString("?apiKey=" + suppliedKey);

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.Equal(0, passedRequests);
        Assert.Equal(0, store.CallCount);
    }

    [Theory]
    [InlineData("/k/known-key/api/search/nip/5260250995")]
    [InlineData("/api/search/nip/5260250995?apiKey=known-key")]
    public async Task KeyRequiredEndpointAcceptsConfiguredPathOrQueryKey(string pathAndQuery)
    {
        var store = new CountingQuotaStore();
        var quotas = new Dictionary<string, int>(StringComparer.Ordinal) { ["known-key"] = 100 };
        int passedRequests = 0;
        var middleware = new ClientQuotaMiddleware(
            _ => { passedRequests++; return Task.CompletedTask; },
            store,
            quotas,
            TimeProvider.System,
            NullLogger<ClientQuotaMiddleware>.Instance);
        var context = CreateContext("203.0.113.17");
        string[] pieces = pathAndQuery.Split('?', 2);
        context.Request.Path = pieces[0];
        if (pieces.Length == 2) context.Request.QueryString = new QueryString("?" + pieces[1]);
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new ClientApiKeyRequiredMetadata()),
            "modern-api"));

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(1, passedRequests);
        Assert.Equal(1, store.CallCount);
    }

    [Fact]
    public async Task IpFallbackQuota_IsSharedByMiddlewareInstances()
    {
        var store = new InMemoryMfApiRequestBudgetStore();
        var clientQuotas = new Dictionary<string, int>(StringComparer.Ordinal);
        int passedRequests = 0;
        RequestDelegate next = _ =>
        {
            Interlocked.Increment(ref passedRequests);
            return Task.CompletedTask;
        };
        var firstReplica = new ClientQuotaMiddleware(
            next, store, clientQuotas, TimeProvider.System, NullLogger<ClientQuotaMiddleware>.Instance);
        var secondReplica = new ClientQuotaMiddleware(
            next, store, clientQuotas, TimeProvider.System, NullLogger<ClientQuotaMiddleware>.Instance);

        for (int request = 0; request < 20; request++)
        {
            var context = CreateContext("203.0.113.17", withEndpoint: true);
            await (request % 2 == 0 ? firstReplica : secondReplica).InvokeAsync(context);
            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        }

        var rejectedContext = CreateContext("203.0.113.17", withEndpoint: true);
        await secondReplica.InvokeAsync(rejectedContext);

        Assert.Equal(20, passedRequests);
        Assert.Equal(StatusCodes.Status429TooManyRequests, rejectedContext.Response.StatusCode);
    }

    [Fact]
    public async Task UnmatchedRouteWithoutEndpoint_SkipsClientQuota()
    {
        var store = new CountingQuotaStore();
        int passedRequests = 0;
        var middleware = new ClientQuotaMiddleware(
            _ => { passedRequests++; return Task.CompletedTask; },
            store,
            new Dictionary<string, int>(StringComparer.Ordinal),
            TimeProvider.System,
            NullLogger<ClientQuotaMiddleware>.Instance);
        var context = CreateContext("203.0.113.17", withEndpoint: false);
        context.Request.Path = "/favicon.ico";

        await middleware.InvokeAsync(context);

        Assert.Equal(1, passedRequests);
        Assert.Equal(0, store.CallCount);
    }

    [Theory]
    [InlineData("/healthz")]
    [InlineData("/livez")]
    public async Task HealthProbeRoutes_SkipClientQuota(string path)
    {
        var store = new CountingQuotaStore();
        int passedRequests = 0;
        var middleware = new ClientQuotaMiddleware(
            _ => { passedRequests++; return Task.CompletedTask; },
            store,
            new Dictionary<string, int>(StringComparer.Ordinal),
            TimeProvider.System,
            NullLogger<ClientQuotaMiddleware>.Instance);
        var context = CreateContext("127.0.0.1", withEndpoint: true);
        context.Request.Path = path;

        await middleware.InvokeAsync(context);

        Assert.Equal(1, passedRequests);
        Assert.Equal(0, store.CallCount);
    }

    private static DefaultHttpContext CreateContext(string remoteIp, bool withEndpoint = false)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        if (withEndpoint)
            context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, "check"));
        return context;
    }

    private sealed class CountingQuotaStore : IClientQuotaStore
    {
        public int CallCount { get; private set; }
        public ValueTask<bool> TryAcquireAsync(DateOnly serviceDay, string clientPartitionKey, int dailyLimit, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            CallCount++;
            return ValueTask.FromResult(true);
        }
    }
}
