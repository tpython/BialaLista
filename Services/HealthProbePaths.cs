namespace WhiteListApi.Services;

using Microsoft.AspNetCore.Http;

/// <summary>
/// Rozpoznaje ścieżki sond liveness i readiness wyłączone z limitowania zapytań.
/// </summary>
internal static class HealthProbePaths
{
    public static bool IsProbePath(PathString path)
        => path.StartsWithSegments("/healthz")
            || path.StartsWithSegments("/livez");
}
