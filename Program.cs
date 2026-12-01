using System.Threading.RateLimiting;
using Azure.Data.Tables;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using WhiteListApi.Configuration;
using WhiteListApi.Core;
using WhiteListApi.Endpoints;
using WhiteListApi.Services;

var builder = WebApplication.CreateBuilder(args);
var mfApiProxyOptions = MfApiProxyOptions.Load(builder.Configuration);

// 1. Kestrel & Bezpieczeństwo wejścia
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 0;
    options.Limits.MaxRequestHeadersTotalSize = 8192;
    options.Limits.MaxConcurrentConnections = 200;
});

// 2. Obsługa nagłówków Reverse Proxy (Azure Container Apps Ingress / Envoy)
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// 3. Cache fallbacku MF: limit przybliżony uwzględnia rozmiar tekstu JSON w pamięci.
builder.Services.AddMemoryCache(options =>
{
    options.SizeLimit = 32 * 1024 * 1024;
});

// 4. HttpClient do Fallbacku na oficjalne API MF
builder.Services.AddHttpClient("MfApi", client =>
{
    client.BaseAddress = new Uri(mfApiProxyOptions.ApiBaseUrl);
    // Each caller applies a deadline that also includes quota storage.
    client.Timeout = Timeout.InfiniteTimeSpan;
    client.DefaultRequestHeaders.UserAgent.ParseAdd("WhiteListProxy/1.0");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

// 5. HttpClient do pobierania plików .7z z MF
builder.Services.AddHttpClient("MfFlatFile", client =>
{
    client.Timeout = TimeSpan.FromMinutes(10);
});

// 6. Azure Blob & Table Storage Client (Managed Identity)
string? blobServiceUri = builder.Configuration["BLOB_STORAGE_URI"] ?? Environment.GetEnvironmentVariable("BLOB_STORAGE_URI");
if (!string.IsNullOrEmpty(blobServiceUri))
{
    builder.Services.AddSingleton(_ => new BlobContainerClient(new Uri(blobServiceUri), new DefaultAzureCredential()));
}

string? tableServiceUri = builder.Configuration["TABLE_STORAGE_URI"] ?? Environment.GetEnvironmentVariable("TABLE_STORAGE_URI");
if (!string.IsNullOrEmpty(tableServiceUri))
{
    string tableName = builder.Configuration["AUDIT_TABLE_NAME"] ?? "whitelist_audit";
    builder.Services.AddSingleton(_ => new TableClient(new Uri(tableServiceUri), tableName, new DefaultAzureCredential()));
}

// Osobne dzienne budżety dla metod search, check i WL2 status.
builder.Services.AddSingleton(mfApiProxyOptions);
builder.Services.AddSingleton(TimeProvider.System);
if (!string.IsNullOrWhiteSpace(tableServiceUri))
{
    builder.Services.AddSingleton(_ => new AzureTableMfApiRequestBudgetStore(
        new TableClient(new Uri(tableServiceUri), mfApiProxyOptions.QuotaTableName, new DefaultAzureCredential())));
    builder.Services.AddSingleton<IMfApiRequestBudgetStore>(sp => sp.GetRequiredService<AzureTableMfApiRequestBudgetStore>());
    builder.Services.AddSingleton<IClientQuotaStore>(sp => sp.GetRequiredService<AzureTableMfApiRequestBudgetStore>());
}
else if (builder.Environment.IsDevelopment())
{
    builder.Services.AddSingleton<InMemoryMfApiRequestBudgetStore>();
    builder.Services.AddSingleton<IMfApiRequestBudgetStore>(sp => sp.GetRequiredService<InMemoryMfApiRequestBudgetStore>());
    builder.Services.AddSingleton<IClientQuotaStore>(sp => sp.GetRequiredService<InMemoryMfApiRequestBudgetStore>());
}
else
{
    builder.Services.AddSingleton<IMfApiRequestBudgetStore, UnavailableMfApiRequestBudgetStore>();
    builder.Services.AddSingleton<InMemoryMfApiRequestBudgetStore>();
    builder.Services.AddSingleton<IClientQuotaStore>(sp => sp.GetRequiredService<InMemoryMfApiRequestBudgetStore>());
}
builder.Services.AddSingleton<IMfApiRequestBudget, MfApiRequestBudget>();

// 7. Usługi w tle i menedżer danych
builder.Services.AddSingleton<AuditLogChannelService>();
builder.Services.AddSingleton<IAuditLogSink>(sp => sp.GetRequiredService<AuditLogChannelService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<AuditLogChannelService>());
builder.Services.AddSingleton<MfApiProxyService>();
builder.Services.AddSingleton<MultiDayWhiteListManager>();
builder.Services.AddHostedService<WhiteListSyncBackgroundService>();

// 8. Rate Limiter (Ochrona CPU/RAM + dzienne limity per klucz ładowane z konfiguracji / env vars)
var clientQuotas = ClientQuotasConfig.LoadClientQuotas(builder.Configuration);
builder.Services.AddSingleton<IReadOnlyDictionary<string, int>>(clientQuotas);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.ContentType = "application/json";
        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            code = "RATE-LIMIT",
            message = "Przekroczono dzienny limit zapytań lub serwer jest chwilowo przeciążony."
        }, token);
    };

    options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
        {
            // Sonda /healthz dla Azure Container Apps nigdy nie może być ograniczana ConcurrencyLimiterem
            if (httpContext.Request.Path.StartsWithSegments("/healthz"))
                return RateLimitPartition.GetNoLimiter("healthz");

            return RateLimitPartition.GetConcurrencyLimiter("CpuRamGuard", _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = 16,
                QueueLimit = 0
            });
        }),

        PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
        {
            // Sonda /healthz nie zużywa dziennego limitu zapytań
            if (httpContext.Request.Path.StartsWithSegments("/healthz"))
                return RateLimitPartition.GetNoLimiter("healthz");

            string clientKey = ClientRateLimitKeyResolver.Resolve(httpContext, clientQuotas);
            if (!clientKey.StartsWith("key:", StringComparison.Ordinal))
            {
                return RateLimitPartition.GetFixedWindowLimiter(clientKey, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 20,
                    Window = TimeSpan.FromDays(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
            }

            return RateLimitPartition.GetNoLimiter(clientKey);
        })
    );
});

var app = builder.Build();

if (!app.Environment.IsDevelopment())
    app.UseForwardedHeaders();
app.UseRouting();
app.UseRateLimiter();
app.UseMiddleware<ClientQuotaMiddleware>();

// Strefa czasowa dla Polski
TimeZoneInfo polandTz = TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Warsaw", out var tz) ? tz : TimeZoneInfo.Local;

// Endpoint diagnostyczny /healthz (Readiness & Liveness probe dla Azure Container Apps)
app.MapGet("/healthz", (MultiDayWhiteListManager manager, AuditLogChannelService auditLog) =>
{
    string[] loadedDates = manager.GetLoadedDates();
    bool isReady = loadedDates.Length > 0;
    var payload = new
    {
        status = isReady ? "Healthy" : "Starting",
        loadedDates,
        memoryAllocatedMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 2),
        auditDroppedEntryCount = auditLog.DroppedEntryCount,
        auditFailedStorageEntryCount = auditLog.FailedStorageEntryCount,
        machineTime = DateTime.UtcNow.ToString("o")
    };

    return isReady ? Results.Ok(payload) : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
}).DisableRateLimiting();

// Wspólny handler dla NIP i REGON zgodny z kodami błędów Ministerstwa Finansów
Func<string, string, string?, string, bool, MultiDayWhiteListManager, CancellationToken, Task<IResult>> checkHandler =
    async (identifier, bankAccount, date, idType, fallbackToNipOnly, manager, ct) =>
    {
        if (idType == "nip" && !PolishIdentifiersValidator.IsValidNip(identifier))
            return Results.BadRequest(new { code = "WL-113", message = "Niepoprawny numer NIP (błędna suma kontrolna lub format)." });

        if (idType == "regon" && !PolishIdentifiersValidator.IsValidRegon(identifier))
            return Results.BadRequest(new { code = "WL-114", message = "Niepoprawny numer REGON (błędna suma kontrolna lub format)." });

        if (!PolishIdentifiersValidator.IsValidNrb(bankAccount))
            return Results.BadRequest(new { code = "WL-115", message = "Niepoprawny numer rachunku bankowego NRB (błędna suma kontrolna lub format)." });

        string targetDateIso = string.IsNullOrEmpty(date)
            ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, polandTz).ToString("yyyy-MM-dd")
            : date;

        if (!DateOnly.TryParseExact(targetDateIso, "yyyy-MM-dd", out _))
            return Results.BadRequest(new { code = "WL-111", message = "Niepoprawny format daty (wymagany format YYYY-MM-DD)." });

        return await manager.CheckAccountAsync(identifier, bankAccount, targetDateIso, idType, ct, fallbackToNipOnly);
    };

// Trasy NIP
app.MapGet("/k/{apiKey}/api/check/nip/{nip}/bank-account/{bankAccount}",
    (string apiKey, string nip, string bankAccount, [FromQuery] string? date, MultiDayWhiteListManager mgr, CancellationToken ct,
        [FromQuery] bool fallbackToNipOnly = false)
        => checkHandler(nip, bankAccount, date, "nip", fallbackToNipOnly, mgr, ct));

app.MapGet("/api/check/nip/{nip}/bank-account/{bankAccount}",
    (string nip, string bankAccount, [FromQuery] string? date, MultiDayWhiteListManager mgr, CancellationToken ct,
        [FromQuery] bool fallbackToNipOnly = false)
        => checkHandler(nip, bankAccount, date, "nip", fallbackToNipOnly, mgr, ct));

// Trasy REGON
app.MapGet("/k/{apiKey}/api/check/regon/{regon}/bank-account/{bankAccount}",
    (string apiKey, string regon, string bankAccount, [FromQuery] string? date, MultiDayWhiteListManager mgr, CancellationToken ct)
        => checkHandler(regon, bankAccount, date, "regon", false, mgr, ct));

app.MapGet("/api/check/regon/{regon}/bank-account/{bankAccount}",
    (string regon, string bankAccount, [FromQuery] string? date, MultiDayWhiteListManager mgr, CancellationToken ct)
        => checkHandler(regon, bankAccount, date, "regon", false, mgr, ct));

app.MapMfApiProxyEndpoints();

app.Run();

public partial class Program { }
