using System.Threading.RateLimiting;
using System.Diagnostics;
using System.Net;
using Azure.Data.Tables;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using WhiteListApi.Configuration;
using WhiteListApi.Core;
using WhiteListApi.Diagnostics;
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

    string[] trustedProxyIps = (builder.Configuration["TRUSTED_PROXY_IPS"] ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    foreach (string value in trustedProxyIps)
    {
        if (!IPAddress.TryParse(value, out IPAddress? address))
            throw new InvalidOperationException($"TRUSTED_PROXY_IPS zawiera niepoprawny adres IP: {value}.");
        options.KnownProxies.Add(address);
    }

    string[] trustedProxyNetworks = (builder.Configuration["TRUSTED_PROXY_NETWORKS"] ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    foreach (string value in trustedProxyNetworks)
    {
        if (!System.Net.IPNetwork.TryParse(value, out System.Net.IPNetwork network))
            throw new InvalidOperationException($"TRUSTED_PROXY_NETWORKS zawiera niepoprawną sieć CIDR: {value}.");
        options.KnownIPNetworks.Add(network);
    }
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
    client.DefaultRequestHeaders.UserAgent.ParseAdd("WhiteListProxy/1.0");
});

// 6. Azure Blob & Table Storage Client (opcjonalne; bez TABLE_STORAGE_URI aplikacja działa w trybie pojedynczej instancji w pamięci)
string? blobServiceUri = builder.Configuration["BLOB_STORAGE_URI"] ?? Environment.GetEnvironmentVariable("BLOB_STORAGE_URI");
string? tableServiceUri = ConfigureStorageAndBudget(builder, mfApiProxyOptions, blobServiceUri);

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

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        // Sondy /healthz i /livez nigdy nie zużywają limitu współbieżności.
        if (HealthProbePaths.IsProbePath(httpContext.Request.Path))
            return RateLimitPartition.GetNoLimiter("health");

        string path = httpContext.Request.Path.Value ?? string.Empty;
        bool isProxyUpstreamRoute = path.Contains("/api/search/", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/api2/status/", StringComparison.OrdinalIgnoreCase);

        if (isProxyUpstreamRoute)
        {
            return RateLimitPartition.GetConcurrencyLimiter("MfUpstream", _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = 8,
                QueueLimit = 0
            });
        }

        return RateLimitPartition.GetConcurrencyLimiter("LocalAndCheck", _ => new ConcurrencyLimiterOptions
        {
            PermitLimit = 32,
            QueueLimit = 0
        });
    });
});

var app = builder.Build();

if (string.IsNullOrWhiteSpace(tableServiceUri) && !app.Environment.IsDevelopment())
{
    app.Logger.LogWarning(
        "Brak TABLE_STORAGE_URI w środowisku {Environment}; budżety MF i limity klientów/IP działają w pamięci procesu (tryb pojedynczej instancji).",
        app.Environment.EnvironmentName);
}

if (!app.Environment.IsDevelopment())
    app.UseForwardedHeaders();
if (mfApiProxyOptions.ConsoleRequestLogging)
    app.UseMiddleware<RequestLoggingMiddleware>();
app.UseRouting();
app.UseRateLimiter();
app.UseMiddleware<ClientQuotaMiddleware>();

// Strefa czasowa dla Polski
TimeZoneInfo polandTz = TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Warsaw", out var tz) ? tz : TimeZoneInfo.Local;

// Sonda liveness dla Dockera / reverse proxy; zwraca 200 OK dopóki serwer HTTP działa (nawet bez załadowanych plików płaskiej listy).
app.MapGet("/livez", () => Results.Ok(new
{
    status = "Alive",
    machineTime = DateTime.UtcNow.ToString("o")
})).DisableRateLimiting();

// Endpoint diagnostyczny /healthz; ingress probes ACA są domyślnie TCP, chyba że skonfigurowano własne.
app.MapGet("/healthz", (MultiDayWhiteListManager manager, AuditLogChannelService auditLog) =>
{
    string[] loadedDates = manager.GetLoadedDates();
    bool isReady = loadedDates.Length > 0;
    using Process process = Process.GetCurrentProcess();
    ContainerMemoryUsage containerMemory = ContainerMemoryUsage.Read();
    var payload = new
    {
        status = isReady ? "Healthy" : "Starting",
        loadedDates,
        memoryAllocatedMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 2),
        processWorkingSetMiB = Math.Round(process.WorkingSet64 / (1024.0 * 1024.0), 2),
        containerMemoryCurrentMiB = ToMiB(containerMemory.CurrentBytes),
        containerMemoryLimitMiB = ToMiB(containerMemory.LimitBytes),
        auditDroppedEntryCount = auditLog.DroppedEntryCount,
        auditFailedStorageEntryCount = auditLog.FailedStorageEntryCount,
        machineTime = DateTime.UtcNow.ToString("o")
    };

    return isReady ? Results.Ok(payload) : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
}).DisableRateLimiting();

static double? ToMiB(long? bytes)
    => bytes is long value ? Math.Round(value / (1024.0 * 1024.0), 2) : null;

// Wspólny handler dla NIP i REGON zgodny z kodami błędów Ministerstwa Finansów
Func<string, string, string?, string, bool, MultiDayWhiteListManager, CancellationToken, Task<IResult>> checkHandler =
    async (identifier, bankAccount, date, idType, fallbackToNipOnly, manager, ct) =>
    {
        DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, polandTz));
        MfApiValidationError? validationError = MfApiInputValidator.ValidateCheck(identifier, idType, bankAccount, date, today);
        if (validationError is not null)
            return Results.BadRequest(new { code = validationError.Code, message = validationError.Message });

        return await manager.CheckAccountAsync(identifier, bankAccount, date!, idType, ct, fallbackToNipOnly);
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
app.MapVersionEndpoints(AppVersionProvider.GetVersion(app.Environment.ContentRootPath));

app.Run();

public partial class Program
{
    /// <summary>
    /// Konfiguruje opcjonalnych klientów Azure Blob/Table Storage oraz dostawcę limitów zapytań MF i klientów.
    /// </summary>
    internal static string? ConfigureStorageAndBudget(
        WebApplicationBuilder builder,
        MfApiProxyOptions mfApiProxyOptions,
        string? blobServiceUri)
    {
        string? tableServiceUri = builder.Configuration["TABLE_STORAGE_URI"] ?? Environment.GetEnvironmentVariable("TABLE_STORAGE_URI");

        DefaultAzureCredential? azureCredential = !string.IsNullOrEmpty(blobServiceUri) || !string.IsNullOrWhiteSpace(tableServiceUri)
            ? new DefaultAzureCredential()
            : null;

        if (!string.IsNullOrEmpty(blobServiceUri))
        {
            builder.Services.AddSingleton(_ => new BlobContainerClient(new Uri(blobServiceUri), azureCredential!));
        }

        if (!string.IsNullOrWhiteSpace(tableServiceUri))
        {
            string tableName = AzureTableNameValidator.GetValidated(
                builder.Configuration["AUDIT_TABLE_NAME"],
                "whitelistAudit",
                "AUDIT_TABLE_NAME");
            builder.Services.AddSingleton(_ => new TableClient(new Uri(tableServiceUri), tableName, azureCredential!));
        }

        // Osobne dzienne budżety dla metod search, check i WL2 status.
        builder.Services.AddSingleton(mfApiProxyOptions);
        builder.Services.AddSingleton(TimeProvider.System);
        if (!string.IsNullOrWhiteSpace(tableServiceUri))
        {
            builder.Services.AddSingleton(_ => new AzureTableMfApiRequestBudgetStore(
                new TableClient(new Uri(tableServiceUri), mfApiProxyOptions.QuotaTableName, azureCredential!)));
            builder.Services.AddSingleton<IMfApiRequestBudgetStore>(sp => sp.GetRequiredService<AzureTableMfApiRequestBudgetStore>());
            builder.Services.AddSingleton<IClientQuotaStore>(sp => sp.GetRequiredService<AzureTableMfApiRequestBudgetStore>());
        }
        else
        {
            builder.Services.AddSingleton<InMemoryMfApiRequestBudgetStore>();
            builder.Services.AddSingleton<IMfApiRequestBudgetStore>(sp => sp.GetRequiredService<InMemoryMfApiRequestBudgetStore>());
            builder.Services.AddSingleton<IClientQuotaStore>(sp => sp.GetRequiredService<InMemoryMfApiRequestBudgetStore>());
        }

        builder.Services.AddSingleton<IMfApiRequestBudget, MfApiRequestBudget>();
        return tableServiceUri;
    }
}
