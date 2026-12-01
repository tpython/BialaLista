namespace WhiteListApi.Services;

using Microsoft.AspNetCore.Http;

public static class ClientRateLimitKeyResolver
{
    public static string Resolve(HttpContext context, IReadOnlyDictionary<string, int> configuredClientQuotas)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(configuredClientQuotas);

        string? configuredKey = GetSuppliedKey(context);
        if (configuredKey is not null && configuredClientQuotas.ContainsKey(configuredKey))
            return $"key:{configuredKey}";

        return $"ip:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
    }

    private static string? GetSuppliedKey(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments("/k", out var remaining))
        {
            string[] segments = remaining.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
            if (segments.Length > 0 && !string.IsNullOrEmpty(segments[0]))
                return segments[0];
        }

        if (context.Request.RouteValues.TryGetValue("apiKey", out object? routeKey)
            && routeKey is string routeKeyText
            && routeKeyText.Length > 0)
        {
            return routeKeyText;
        }

        if (context.Request.Query.TryGetValue("apiKey", out var queryKeys)
            && queryKeys.Count == 1
            && !string.IsNullOrEmpty(queryKeys[0]))
        {
            return queryKeys[0];
        }

        return null;
    }
}
