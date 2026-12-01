namespace WhiteListApi.Tests;

using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using WhiteListApi.Configuration;
using WhiteListApi.Core;
using WhiteListApi.Services;

public sealed class MfApiProxyServiceTests
{
    private const string SearchDate = "2026-11-30";

    [Theory]
    [InlineData(MfApiOperation.SearchBankAccount, "94102010260000140201648043", "api/search/bank-account/94102010260000140201648043")]
    [InlineData(MfApiOperation.SearchBankAccounts, "94102010260000140201648043,61109010140000071219812874", "api/search/bank-accounts/94102010260000140201648043,61109010140000071219812874")]
    [InlineData(MfApiOperation.SearchNip, "5260250995", "api/search/nip/5260250995")]
    [InlineData(MfApiOperation.SearchNips, "5260250995,1234563218", "api/search/nips/5260250995,1234563218")]
    [InlineData(MfApiOperation.SearchRegon, "012584144", "api/search/regon/012584144")]
    [InlineData(MfApiOperation.SearchRegons, "012584144,015217423", "api/search/regons/012584144,015217423")]
    [InlineData(MfApiOperation.StatusByNip, "5260250995", "api2/status/nip/5260250995")]
    public async Task ForwardsAllowlistedOperation_AndOnlyDateQuery(MfApiOperation operation, string packedIdentifiers, string expectedPath)
    {
        string[] identifiers = packedIdentifiers.Split(',');
        var handler = new RecordingHandler((_, _) => Task.FromResult(JsonResponse("{\"result\":{\"requestId\":\"mf-id\"}}")));
        var audit = new RecordingAuditSink();
        var budget = new StubBudget(true);
        var service = CreateService(handler, budget, audit);
        var context = CreateContext();
        context.Request.Headers["X-Api-Key"] = "client-secret";
        context.Request.QueryString = new QueryString("?apiKey=client-secret&unused=drop-me");

        await service.ForwardAsync(context, operation, identifiers, operation == MfApiOperation.StatusByNip ? null : SearchDate, CancellationToken.None);

        Assert.Equal("MfApi", handler.ClientName);
        Assert.Equal(1, handler.CallCount);
        Assert.Equal($"{expectedPath}{(operation == MfApiOperation.StatusByNip ? "" : $"?date={SearchDate}")}", handler.RequestUri?.PathAndQuery.TrimStart('/'));
        Assert.DoesNotContain("apiKey", handler.RequestUri?.Query ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unused", handler.RequestUri?.Query ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.False(handler.RequestHeaders?.Contains("X-Api-Key") ?? false);
        Assert.Equal(1, budget.CallCount);
        Assert.Equal(operation == MfApiOperation.StatusByNip ? MfApiRequestCategory.Wl2 : MfApiRequestCategory.Search, budget.LastCategory);
        Assert.Equal((int)HttpStatusCode.OK, context.Response.StatusCode);
        Assert.Single(audit.Entries);
        Assert.Equal(operation.ToString(), audit.Entries[0].Operation);
        Assert.Equal((int)HttpStatusCode.OK, audit.Entries[0].StatusCode);
        Assert.DoesNotContain("client-secret", System.Text.Json.JsonSerializer.Serialize(audit.Entries[0]));
    }

    [Fact]
    public async Task PreservesJsonErrorStatusContentTypeAndBody()
    {
        const string body = "{\"code\":\"WL-429\",\"requestId\":\"mf-error-id\"}";
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/problem+json")
        };
        var handler = new RecordingHandler((_, _) => Task.FromResult(response));
        var audit = new RecordingAuditSink();
        var context = CreateContext();

        await CreateService(handler, new StubBudget(true), audit)
            .ForwardAsync(context, MfApiOperation.SearchNip, ["5260250995"], SearchDate, CancellationToken.None);

        Assert.Equal((int)HttpStatusCode.TooManyRequests, context.Response.StatusCode);
        Assert.Equal(response.Content.Headers.ContentType!.ToString(), context.Response.ContentType);
        Assert.Equal(body, await ReadBodyAsync(context));
        Assert.Equal((int)HttpStatusCode.TooManyRequests, audit.Entries.Single().StatusCode);
        Assert.DoesNotContain(body, System.Text.Json.JsonSerializer.Serialize(audit.Entries));
    }

    [Fact]
    public async Task InvalidIdentifierAndDateAreForwardedToMf()
    {
        var handler = new RecordingHandler((_, _) => Task.FromResult(JsonResponse("{}")));
        var budget = new StubBudget(true);
        var context = CreateContext();

        await CreateService(handler, budget, new RecordingAuditSink())
            .ForwardAsync(context, MfApiOperation.SearchNip, ["5260250994"], "30-11-2026", CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(1, handler.CallCount);
        Assert.Equal(1, budget.CallCount);
        Assert.Equal("/api/search/nip/5260250994?date=30-11-2026", handler.RequestUri?.PathAndQuery);
    }

    [Fact]
    public async Task ExhaustedBudgetReturns429WithoutUpstreamCall()
    {
        var handler = new RecordingHandler((_, _) => Task.FromResult(JsonResponse("{}")));
        var audit = new RecordingAuditSink();
        var context = CreateContext();

        await CreateService(handler, new StubBudget(false), audit)
            .ForwardAsync(context, MfApiOperation.SearchNip, ["5260250995"], SearchDate, CancellationToken.None);

        Assert.Equal(StatusCodes.Status429TooManyRequests, context.Response.StatusCode);
        Assert.Equal(0, handler.CallCount);
        Assert.Equal("MF-API-QUOTA", System.Text.Json.JsonDocument.Parse(await ReadBodyAsync(context)).RootElement.GetProperty("code").GetString());
        Assert.Equal(StatusCodes.Status429TooManyRequests, audit.Entries.Single().StatusCode);
    }

    [Fact]
    public async Task UnavailableBudgetReturns503WithoutUpstreamCall()
    {
        var handler = new RecordingHandler((_, _) => Task.FromResult(JsonResponse("{}")));
        var audit = new RecordingAuditSink();
        var context = CreateContext();

        await CreateService(handler, new UnavailableBudget(), audit)
            .ForwardAsync(context, MfApiOperation.SearchNip, ["5260250995"], SearchDate, CancellationToken.None);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal(0, handler.CallCount);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, audit.Entries.Single().StatusCode);
    }

    [Fact]
    public async Task UpstreamTimeoutMapsTo502()
    {
        var handler = new RecordingHandler((_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("upstream timeout")));
        var context = CreateContext();

        await CreateService(handler, new StubBudget(true), new RecordingAuditSink())
            .ForwardAsync(context, MfApiOperation.SearchNip, ["5260250995"], SearchDate, CancellationToken.None);

        Assert.Equal(StatusCodes.Status502BadGateway, context.Response.StatusCode);
    }

    [Fact]
    public async Task NonJsonAndTransportFailuresReturnSafe502()
    {
        foreach (bool throwTransportError in new[] { false, true })
        {
            var handler = new RecordingHandler((_, _) => throwTransportError
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("private transport detail"))
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("secret upstream html", Encoding.UTF8, "text/html")
                }));
            var audit = new RecordingAuditSink();
            var context = CreateContext();

            await CreateService(handler, new StubBudget(true), audit)
                .ForwardAsync(context, MfApiOperation.SearchNip, ["5260250995"], SearchDate, CancellationToken.None);

            Assert.Equal(StatusCodes.Status502BadGateway, context.Response.StatusCode);
            string responseBody = await ReadBodyAsync(context);
            Assert.DoesNotContain("secret upstream html", responseBody);
            Assert.DoesNotContain("private transport detail", responseBody);
            Assert.Equal(StatusCodes.Status502BadGateway, audit.Entries.Single().StatusCode);
            Assert.DoesNotContain("secret upstream html", System.Text.Json.JsonSerializer.Serialize(audit.Entries));
        }
    }

    [Fact]
    public async Task JsonContentTypeWithMalformedBodyIsPassedThrough()
    {
        var handler = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("  <!doctype html><html>private gateway page</html>", Encoding.UTF8, "application/json")
        }));
        var audit = new RecordingAuditSink();
        var context = CreateContext();

        await CreateService(handler, new StubBudget(true), audit)
            .ForwardAsync(context, MfApiOperation.SearchNip, ["5260250995"], SearchDate, CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("application/json; charset=utf-8", context.Response.ContentType);
        Assert.Equal("  <!doctype html><html>private gateway page</html>", await ReadBodyAsync(context));
        Assert.Equal(StatusCodes.Status200OK, audit.Entries.Single().StatusCode);
    }

    [Fact]
    public async Task TimeoutAfterStreamingStartsAbortsDownstreamConnection()
    {
        var handler = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream())
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") }
            }
        }));
        var audit = new RecordingAuditSink();
        var context = CreateContext();
        var lifetime = new TrackingRequestLifetimeFeature();
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        var options = new MfApiProxyOptions { RequestTimeoutSeconds = 1 };

        await CreateService(handler, new StubBudget(true), audit, options)
            .ForwardAsync(context, MfApiOperation.SearchNip, ["5260250995"], SearchDate, CancellationToken.None);

        Assert.True(lifetime.Aborted);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(StatusCodes.Status504GatewayTimeout, audit.Entries.Single().StatusCode);
        Assert.Equal("{", await ReadBodyAsync(context));
    }

    [Fact]
    public async Task UpstreamBodyFailureAfterStreamingStartsAbortsDownstreamConnection()
    {
        var handler = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new BrokenAfterPrefixStream())
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") }
            }
        }));
        var context = CreateContext();
        var lifetime = new TrackingRequestLifetimeFeature();
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);

        var audit = new RecordingAuditSink();
        await CreateService(handler, new StubBudget(true), audit)
            .ForwardAsync(context, MfApiOperation.SearchNip, ["5260250995"], SearchDate, CancellationToken.None);

        Assert.True(lifetime.Aborted);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(StatusCodes.Status502BadGateway, audit.Entries.Single().StatusCode);
        Assert.Equal("{\"partial\":", await ReadBodyAsync(context));
    }

    [Fact]
    public async Task ClientCancellationIsPropagatedAndDoesNotRetry()
    {
        var enteredHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RecordingHandler(async (_, ct) =>
        {
            enteredHandler.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return JsonResponse("{}");
        });
        var context = CreateContext();
        using var cts = new CancellationTokenSource();
        Task forwarding = CreateService(handler, new StubBudget(true), new RecordingAuditSink())
            .ForwardAsync(context, MfApiOperation.SearchNip, ["5260250995"], SearchDate, cts.Token);

        await enteredHandler.Task;
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => forwarding);
        Assert.Equal(1, handler.CallCount);
        Assert.True(handler.LastCancellationToken.IsCancellationRequested);
    }

    private static MfApiProxyService CreateService(
        RecordingHandler handler,
        IMfApiRequestBudget budget,
        IAuditLogSink audit,
        MfApiProxyOptions? options = null)
        => new(new RecordingHttpClientFactory(handler), budget, audit, options ?? new MfApiProxyOptions(), TimeProvider.System, NullLogger<MfApiProxyService>.Instance);

    private static DefaultHttpContext CreateContext()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static HttpResponseMessage JsonResponse(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    private sealed class StubBudget(bool allowed) : IMfApiRequestBudget
    {
        public int CallCount { get; private set; }
        public MfApiRequestCategory? LastCategory { get; private set; }
        public ValueTask<bool> TryAcquireAsync(MfApiRequestCategory category, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            CallCount++;
            LastCategory = category;
            return ValueTask.FromResult(allowed);
        }
    }

    private sealed class UnavailableBudget : IMfApiRequestBudget
    {
        public ValueTask<bool> TryAcquireAsync(MfApiRequestCategory category, CancellationToken ct)
            => ValueTask.FromException<bool>(new MfApiRequestBudgetUnavailableException("unavailable"));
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

    private sealed class RecordingHttpClientFactory(RecordingHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            handler.ClientName = name;
            return new HttpClient(handler) { BaseAddress = new Uri("https://mf.test/") };
        }
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sendAsync) : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public string? ClientName { get; set; }
        public Uri? RequestUri { get; private set; }
        public System.Net.Http.Headers.HttpRequestHeaders? RequestHeaders { get; private set; }
        public CancellationToken LastCancellationToken { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            RequestUri = request.RequestUri;
            RequestHeaders = request.Headers;
            LastCancellationToken = cancellationToken;
            return sendAsync(request, cancellationToken);
        }
    }

    private sealed class StallingStream : Stream
    {
        private bool _sentPrefix;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentPrefix)
            {
                _sentPrefix = true;
                buffer.Span[0] = (byte)'{';
                return ValueTask.FromResult(1);
            }

            return StallAsync(cancellationToken);
        }
        private static async ValueTask<int> StallAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BrokenAfterPrefixStream : Stream
    {
        private bool _sentPrefix;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentPrefix)
            {
                _sentPrefix = true;
                ReadOnlySpan<byte> prefix = "{\"partial\":"u8;
                prefix.CopyTo(buffer.Span);
                return ValueTask.FromResult(prefix.Length);
            }

            return ValueTask.FromException<int>(new IOException("upstream stream failed"));
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TrackingRequestLifetimeFeature : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        public bool Aborted { get; private set; }
        public void Abort() => Aborted = true;
    }
}
