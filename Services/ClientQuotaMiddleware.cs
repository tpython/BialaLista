namespace WhiteListApi.Services;

using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

public sealed class ClientQuotaMiddleware(
    RequestDelegate next,
    IClientQuotaStore quotaStore,
    IReadOnlyDictionary<string, int> clientQuotas,
    TimeProvider timeProvider,
    ILogger<ClientQuotaMiddleware> logger)
{
    private static readonly TimeZoneInfo PolandTimeZone = TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Warsaw", out var timeZone)
        ? timeZone
        : TimeZoneInfo.Local;

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments("/healthz"))
        {
            await next(context);
            return;
        }

        Endpoint? endpoint = context.GetEndpoint();
        if (endpoint is null)
        {
            await next(context);
            return;
        }

        string partitionKey = ClientRateLimitKeyResolver.Resolve(context, clientQuotas);
        bool isConfiguredClient = partitionKey.StartsWith("key:", StringComparison.Ordinal);
        bool keyRequired = endpoint.Metadata.GetMetadata<ClientApiKeyRequiredMetadata>() is not null;
        if (keyRequired && !isConfiguredClient)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(new
            {
                code = "API-KEY-REQUIRED",
                message = "Wymagany jest skonfigurowany klucz klienta w ścieżce /k/{apiKey} albo parametrze apiKey."
            }, context.RequestAborted);
            return;
        }

        int dailyLimit = isConfiguredClient ? clientQuotas[partitionKey[4..]] : 20;
        DateOnly serviceDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timeProvider.GetUtcNow(), PolandTimeZone).DateTime);

        try
        {
            if (!await quotaStore.TryAcquireAsync(serviceDay, partitionKey, dailyLimit, context.RequestAborted))
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsJsonAsync(new
                {
                    code = "RATE-LIMIT",
                    message = isConfiguredClient
                        ? "Przekroczono dzienny limit zapytań dla tego klucza klienta."
                        : "Przekroczono dzienny limit zapytań dla adresu IP."
                }, context.RequestAborted);
                return;
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            string partitionLabel = partitionKey.StartsWith("key:", StringComparison.Ordinal)
                ? "key:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(partitionKey[4..])).AsSpan(0, 8))
                : partitionKey;
            logger.LogError(ex, "Współdzielony licznik limitu klienta jest niedostępny dla partycji {ClientPartition}.", partitionLabel);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(new
            {
                code = "CLIENT-QUOTA-UNAVAILABLE",
                message = "Nie można bezpiecznie sprawdzić współdzielonego limitu klienta."
            }, context.RequestAborted);
            return;
        }

        await next(context);
    }
}
