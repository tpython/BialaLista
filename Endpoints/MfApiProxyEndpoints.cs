namespace WhiteListApi.Endpoints;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using WhiteListApi.Core;
using WhiteListApi.Services;

public static class MfApiProxyEndpoints
{
    public static IEndpointRouteBuilder MapMfApiProxyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        MapRouteSet(endpoints, string.Empty);
        MapRouteSet(endpoints, "/k/{apiKey}");
        return endpoints;
    }

    private static void MapRouteSet(IEndpointRouteBuilder endpoints, string prefix)
    {
        RequireClientKey(endpoints.MapGet($"{prefix}/api/search/bank-account/{{bankAccount}}",
            (HttpContext context, string bankAccount, [FromQuery] string? date, MfApiProxyService proxy, CancellationToken ct)
                => ForwardAsync(context, proxy, MfApiOperation.SearchBankAccount, [bankAccount], date, ct)));

        RequireClientKey(endpoints.MapGet($"{prefix}/api/search/bank-accounts/{{bankAccounts}}",
            (HttpContext context, string bankAccounts, [FromQuery] string? date, MfApiProxyService proxy, CancellationToken ct)
                => ForwardAsync(context, proxy, MfApiOperation.SearchBankAccounts, SplitList(bankAccounts), date, ct)));

        RequireClientKey(endpoints.MapGet($"{prefix}/api/search/nip/{{nip}}",
            (HttpContext context, string nip, [FromQuery] string? date, MfApiProxyService proxy, CancellationToken ct)
                => ForwardAsync(context, proxy, MfApiOperation.SearchNip, [nip], date, ct)));

        RequireClientKey(endpoints.MapGet($"{prefix}/api/search/nips/{{nips}}",
            (HttpContext context, string nips, [FromQuery] string? date, MfApiProxyService proxy, CancellationToken ct)
                => ForwardAsync(context, proxy, MfApiOperation.SearchNips, SplitList(nips), date, ct)));

        RequireClientKey(endpoints.MapGet($"{prefix}/api/search/regon/{{regon}}",
            (HttpContext context, string regon, [FromQuery] string? date, MfApiProxyService proxy, CancellationToken ct)
                => ForwardAsync(context, proxy, MfApiOperation.SearchRegon, [regon], date, ct)));

        RequireClientKey(endpoints.MapGet($"{prefix}/api/search/regons/{{regons}}",
            (HttpContext context, string regons, [FromQuery] string? date, MfApiProxyService proxy, CancellationToken ct)
                => ForwardAsync(context, proxy, MfApiOperation.SearchRegons, SplitList(regons), date, ct)));

        RequireClientKey(endpoints.MapGet($"{prefix}/api2/status/nip/{{nip}}",
            (HttpContext context, string nip, [FromQuery] string? date, MfApiProxyService proxy, CancellationToken ct)
                => ForwardAsync(context, proxy, MfApiOperation.StatusByNip, [nip], date, ct)));
    }

    private static RouteHandlerBuilder RequireClientKey(RouteHandlerBuilder endpoint)
    {
        endpoint.WithMetadata(new ClientApiKeyRequiredMetadata());
        return endpoint;
    }

    private static async Task ForwardAsync(
        HttpContext context,
        MfApiProxyService proxy,
        MfApiOperation operation,
        IReadOnlyList<string> identifiers,
        string? date,
        CancellationToken ct)
    {
        await proxy.ForwardAsync(context, operation, identifiers, date, ct);
    }

    private static string[] SplitList(string values) => values.Split(',', StringSplitOptions.TrimEntries);
}
