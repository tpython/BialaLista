namespace WhiteListApi.Tests;

using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using WhiteListApi.Services;
using Xunit;

public sealed class RequestLoggingMiddlewareTests
{
    [Theory]
    [InlineData("/livez")]
    [InlineData("/healthz")]
    [InlineData("/healthz/ready")]
    public async Task HealthProbePaths_AreNotLogged(string path)
    {
        var logger = new RecordingLogger();
        var middleware = new RequestLoggingMiddleware(
            ctx => { ctx.Response.StatusCode = StatusCodes.Status200OK; return Task.CompletedTask; },
            logger);
        var context = CreateContext("GET", path, remoteIp: "127.0.0.1");

        await middleware.InvokeAsync(context);

        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task LogsRequestMethodPathQueryStatusAndClientIp()
    {
        var logger = new RecordingLogger();
        var middleware = new RequestLoggingMiddleware(
            ctx => { ctx.Response.StatusCode = StatusCodes.Status200OK; return Task.CompletedTask; },
            logger);
        var context = CreateContext(
            "GET",
            "/api/check/nip/5260250995/bank-account/02102010260000140201648043",
            query: "?date=2026-12-01&fallbackToNipOnly=true",
            remoteIp: "203.0.113.17");

        await middleware.InvokeAsync(context);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("HTTP GET /api/check/nip/5260250995/bank-account/02102010260000140201648043?date=2026-12-01&fallbackToNipOnly=true -> 200 in ", entry.Message);
        Assert.Contains("(clientIp=203.0.113.17)", entry.Message);
    }

    [Theory]
    [InlineData("/k/secret-token-123/api/search/nip/5260250995", "/k/***/api/search/nip/5260250995")]
    [InlineData("/K/secret-token-123/api/check/nip/5260250995/bank-account/02102010260000140201648043", "/k/***/api/check/nip/5260250995/bank-account/02102010260000140201648043")]
    [InlineData("/k/secret-token-123", "/k/***")]
    [InlineData("/k/secret-token-123/", "/k/***/")]
    public async Task MasksApiKeyInPathPrefix(string rawPath, string expectedMaskedPath)
    {
        var logger = new RecordingLogger();
        var middleware = new RequestLoggingMiddleware(
            ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; },
            logger);
        var context = CreateContext("GET", rawPath, remoteIp: "198.51.100.10");

        await middleware.InvokeAsync(context);

        var entry = Assert.Single(logger.Entries);
        Assert.DoesNotContain("secret-token-123", entry.Message);
        Assert.Contains($"HTTP GET {expectedMaskedPath} -> 401 in ", entry.Message);
    }

    [Theory]
    [InlineData("?apiKey=secret-query-key", "?apiKey=***")]
    [InlineData("?date=2026-12-01&apiKey=secret-query-key", "?date=2026-12-01&apiKey=***")]
    [InlineData("?APIKEY=secret-query-key&date=2026-12-01", "?apiKey=***&date=2026-12-01")]
    [InlineData("?%61piKey=secret-query-key&date=2026-12-01", "?apiKey=***&date=2026-12-01")]
    public async Task MasksApiKeyInQueryString(string rawQuery, string expectedQuery)
    {
        var logger = new RecordingLogger();
        var middleware = new RequestLoggingMiddleware(
            ctx => { ctx.Response.StatusCode = StatusCodes.Status200OK; return Task.CompletedTask; },
            logger);
        var context = CreateContext("GET", "/api/search/nip/5260250995", query: rawQuery, remoteIp: "198.51.100.10");

        await middleware.InvokeAsync(context);

        var entry = Assert.Single(logger.Entries);
        Assert.DoesNotContain("secret-query-key", entry.Message);
        Assert.Contains($"HTTP GET /api/search/nip/5260250995{expectedQuery} -> 200 in ", entry.Message);
    }

    [Fact]
    public async Task DownstreamUnhandledException_LogsStatus500AndRethrows()
    {
        var logger = new RecordingLogger();
        var middleware = new RequestLoggingMiddleware(
            _ => throw new InvalidOperationException("boom"),
            logger);
        var context = CreateContext("GET", "/api/search/nip/5260250995", query: "?apiKey=top-secret", remoteIp: "198.51.100.10");

        await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(context));

        var entry = Assert.Single(logger.Entries);
        Assert.DoesNotContain("top-secret", entry.Message);
        Assert.Contains("HTTP GET /api/search/nip/5260250995?apiKey=*** -> 500 in ", entry.Message);
    }

    [Fact]
    public async Task ControlCharactersInPathAndQuery_AreSanitized()
    {
        var logger = new RecordingLogger();
        var middleware = new RequestLoggingMiddleware(
            ctx => { ctx.Response.StatusCode = StatusCodes.Status404NotFound; return Task.CompletedTask; },
            logger);
        var context = CreateContext("GET", "/bad\r\npath", query: "?x=a\nb", remoteIp: "198.51.100.10");

        await middleware.InvokeAsync(context);

        var entry = Assert.Single(logger.Entries);
        Assert.DoesNotContain("\r", entry.Message);
        Assert.DoesNotContain("\n", entry.Message);
        Assert.Contains("/bad__path?x=a_b", entry.Message);
    }

    private static DefaultHttpContext CreateContext(string method, string path, string? query = null, string? remoteIp = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        if (!string.IsNullOrEmpty(query))
            context.Request.QueryString = new QueryString(query);
        if (remoteIp is not null)
            context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        return context;
    }

    private sealed class RecordingLogger : ILogger<RequestLoggingMiddleware>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
