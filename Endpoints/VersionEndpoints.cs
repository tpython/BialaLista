namespace WhiteListApi.Endpoints;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using WhiteListApi.Services;

/// <summary>
/// Rejestruje endpoint wersji aplikacji wymagający skonfigurowanego klucza klienta.
/// </summary>
public static class VersionEndpoints
{
    public static IEndpointRouteBuilder MapVersionEndpoints(this IEndpointRouteBuilder endpoints, string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);

        MapVersionRoute(endpoints, "/version", version);
        MapVersionRoute(endpoints, "/k/{apiKey}/version", version);
        return endpoints;
    }

    private static void MapVersionRoute(IEndpointRouteBuilder endpoints, string pattern, string version)
    {
        endpoints.MapGet(pattern, () => Results.Ok(new { version }))
            .WithMetadata(new ClientApiKeyRequiredMetadata());
    }
}
