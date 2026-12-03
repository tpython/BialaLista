namespace WhiteListApi.Services;

using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

/// <summary>
/// Loguje żądania HTTP na standardowe wyjście (np. Coolify Runtime Logs) z pominięciem sond zdrowia i maskowaniem apiKey.
/// </summary>
public sealed partial class RequestLoggingMiddleware(
    RequestDelegate next,
    ILogger<RequestLoggingMiddleware> logger)
{
    private const string RedactedPlaceholder = "***";

    public async Task InvokeAsync(HttpContext context)
    {
        if (HealthProbePaths.IsProbePath(context.Request.Path)
            || !logger.IsEnabled(LogLevel.Information))
        {
            await next(context);
            return;
        }

        long startTimestamp = Stopwatch.GetTimestamp();
        bool unhandledException = false;
        try
        {
            await next(context);
        }
        catch
        {
            unhandledException = true;
            throw;
        }
        finally
        {
            double elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            int statusCode = unhandledException && !context.Response.HasStarted
                ? StatusCodes.Status500InternalServerError
                : context.Response.StatusCode;

            string method = SanitizeForLog(context.Request.Method);
            string sanitizedPath = SanitizePath(context.Request.Path);
            string sanitizedQuery = SanitizeQuery(context.Request.QueryString, context.Request.Query);
            string clientIp = SanitizeForLog(context.Connection.RemoteIpAddress?.ToString() ?? "unknown");

            LogRequest(logger, method, sanitizedPath, sanitizedQuery, statusCode, elapsedMs, clientIp);
        }
    }

    internal static string SanitizePath(PathString path)
    {
        string rawPath = path.Value ?? string.Empty;
        if (!path.StartsWithSegments("/k", StringComparison.OrdinalIgnoreCase, out PathString remaining))
            return SanitizeForLog(rawPath);

        string rem = remaining.Value ?? string.Empty;
        int keyStart = 0;
        while (keyStart < rem.Length && rem[keyStart] == '/')
            keyStart++;

        if (keyStart >= rem.Length)
            return SanitizeForLog(rawPath);

        int nextSlash = rem.IndexOf('/', keyStart);
        string masked = nextSlash >= 0
            ? "/k/" + RedactedPlaceholder + rem[nextSlash..]
            : "/k/" + RedactedPlaceholder;

        return SanitizeForLog(masked);
    }

    internal static string SanitizeQuery(QueryString queryString, IQueryCollection query)
    {
        if (!queryString.HasValue || string.IsNullOrEmpty(queryString.Value) || queryString.Value == "?")
            return string.Empty;

        if (query.Count == 0)
            return SanitizeForLog(queryString.Value);

        var builder = new StringBuilder(queryString.Value.Length);
        bool first = true;
        foreach (var pair in query)
        {
            bool isApiKey = string.Equals(pair.Key, "apiKey", StringComparison.OrdinalIgnoreCase);
            if (isApiKey)
            {
                AppendQueryParam(builder, ref first, "apiKey", RedactedPlaceholder);
                continue;
            }

            if (pair.Value.Count == 0)
            {
                AppendQueryParam(builder, ref first, SanitizeForLog(pair.Key), string.Empty);
                continue;
            }

            foreach (string? value in pair.Value)
                AppendQueryParam(builder, ref first, SanitizeForLog(pair.Key), SanitizeForLog(value ?? string.Empty));
        }

        return builder.ToString();
    }

    private static void AppendQueryParam(StringBuilder builder, ref bool first, string key, string value)
    {
        builder.Append(first ? '?' : '&');
        first = false;
        builder.Append(key);
        if (value.Length > 0)
        {
            builder.Append('=');
            builder.Append(value);
        }
    }

    private static string SanitizeForLog(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        bool hasControlChar = false;
        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                hasControlChar = true;
                break;
            }
        }

        if (!hasControlChar)
            return value;

        return string.Create(value.Length, value, static (span, src) =>
        {
            for (int i = 0; i < src.Length; i++)
                span[i] = char.IsControl(src[i]) ? '_' : src[i];
        });
    }

    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Information,
        Message = "HTTP {Method} {Path}{QueryString} -> {StatusCode} in {ElapsedMs:F1} ms (clientIp={ClientIp})")]
    private static partial void LogRequest(
        ILogger logger,
        string method,
        string path,
        string queryString,
        int statusCode,
        double elapsedMs,
        string clientIp);
}
