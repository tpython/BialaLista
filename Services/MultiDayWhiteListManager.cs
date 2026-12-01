namespace WhiteListApi.Services;

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using WhiteListApi.Configuration;
using WhiteListApi.Core;
using WhiteListApi.Storage;

public sealed record DaySnapshot(
    string DateYyyyMmDd,
    WhiteListBinaryStore BinaryStore,
    VirtualAccountMaskMatcher MaskMatcher,
    string BinaryFilePath) : IDisposable
{
    public void Dispose()
    {
        BinaryStore.Dispose();
        // Plik binarny nie jest usuwany w Dispose!
        // Retencją i usuwaniem przeterminowanych plików zarządza wyłącznie EnforceRetentionPolicy.
    }
}

public sealed class MultiDayWhiteListManager : IDisposable
{
    private readonly ConcurrentDictionary<string, DaySnapshot> _snapshots = new();
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _fallbackCache;
    private readonly AuditLogChannelService _auditChannel;
    private readonly IMfApiRequestBudget _mfApiRequestBudget;
    private readonly TimeSpan _requestTimeout;
    private readonly ILogger<MultiDayWhiteListManager> _logger;
    private readonly TimeZoneInfo _polandTz;

    public MultiDayWhiteListManager(
        IHttpClientFactory httpClientFactory,
        IMemoryCache fallbackCache,
        AuditLogChannelService auditChannel,
        ILogger<MultiDayWhiteListManager> logger,
        IMfApiRequestBudget mfApiRequestBudget,
        MfApiProxyOptions? proxyOptions = null)
    {
        _httpClientFactory = httpClientFactory;
        _fallbackCache = fallbackCache;
        _auditChannel = auditChannel;
        _mfApiRequestBudget = mfApiRequestBudget;
        _requestTimeout = proxyOptions?.RequestTimeout ?? TimeSpan.FromSeconds(15);
        _logger = logger;
        _polandTz = TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Warsaw", out var tz) ? tz : TimeZoneInfo.Local;
    }

    public string[] GetLoadedDates() => [.. _snapshots.Keys];
    public bool HasDayLoaded(string rawDate) => _snapshots.ContainsKey(rawDate);

    public void RegisterOrUpdateDay(string dateIso, string binPath, int iterations, IEnumerable<string> masks)
    {
        string rawDate = dateIso.Replace("-", "");
        var store = new WhiteListBinaryStore(binPath, iterations);
        var matcher = new VirtualAccountMaskMatcher(masks);
        var newSnapshot = new DaySnapshot(rawDate, store, matcher, binPath);

        _snapshots.AddOrUpdate(rawDate, newSnapshot, (key, oldSnapshot) =>
        {
            Task.Run(async () =>
            {
                await Task.Delay(5000);
                oldSnapshot.Dispose();
            });
            return newSnapshot;
        });
    }

    public void EnforceRetentionPolicy(DateTime currentPolishDate)
    {
        var allowedDates = new HashSet<string>(StringComparer.Ordinal)
        {
            currentPolishDate.ToString("yyyyMMdd"),
            currentPolishDate.AddDays(-1).ToString("yyyyMMdd"),
            currentPolishDate.AddDays(-2).ToString("yyyyMMdd")
        };

        foreach (var key in _snapshots.Keys)
        {
            if (!allowedDates.Contains(key) && _snapshots.TryRemove(key, out var oldSnapshot))
            {
                oldSnapshot.Dispose();
                try
                {
                    if (File.Exists(oldSnapshot.BinaryFilePath))
                        File.Delete(oldSnapshot.BinaryFilePath);

                    string metaPath = Path.ChangeExtension(oldSnapshot.BinaryFilePath, ".meta.json");
                    if (File.Exists(metaPath))
                        File.Delete(metaPath);
                }
                catch { }
            }
        }
    }

    public async Task<IResult> CheckAccountAsync(
        string identifier,
        string bankAccount,
        string dateIso,
        string idType,
        CancellationToken ct,
        bool fallbackToNipOnly = false)
    {
        string rawDate = dateIso.Replace("-", "");
        // Plik płaski MF zawiera skróty dla NIP z rachunkiem (Data + NIP + NRB) i bez rachunku (Data + NIP).
        // Zapytania dla numeru REGON nie mogą być sprawdzane w pliku płaskim i trafiają bezpośrednio do Fallbacku MF API.
        if (idType.Equals("nip", StringComparison.OrdinalIgnoreCase) && _snapshots.TryGetValue(rawDate, out DaySnapshot? snapshot))
        {
            try
            {
                UInt128 hash = WhiteListHasher.ComputeTruncatedHash(rawDate, identifier, bankAccount, snapshot.BinaryStore.Iterations);
                bool accountMatched = snapshot.BinaryStore.ContainsHash(hash);
                if (!accountMatched)
                    accountMatched = snapshot.MaskMatcher.TryMatchAnyMask(rawDate, identifier, bankAccount, snapshot.BinaryStore);

                bool nipOnlyMatched = false;
                if (!accountMatched && fallbackToNipOnly)
                {
                    UInt128 nipOnlyHash = WhiteListHasher.ComputeTruncatedHash(
                        rawDate, identifier, ReadOnlySpan<char>.Empty, snapshot.BinaryStore.Iterations);
                    nipOnlyMatched = snapshot.BinaryStore.ContainsHash(nipOnlyHash);
                }

                string assignedStr = accountMatched ? "TAK" : "NIE";
                string lookupMatch = accountMatched ? "ACCOUNT" : nipOnlyMatched ? "NIP_ONLY" : "NONE";
                string reqId = Guid.NewGuid().ToString("N")[..18];

                DateTime nowInPoland = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _polandTz);
                string reqDateFormatted = nowInPoland.ToString("dd-MM-yyyy HH:mm:ss");

                _auditChannel.Enqueue(new AuditLogEntry(
                    reqId, DateTime.UtcNow.ToString("o"), dateIso, identifier, bankAccount, assignedStr, "LOCAL_BIN"));

                if (fallbackToNipOnly)
                {
                    return Results.Ok(new
                    {
                        result = new
                        {
                            accountAssigned = assignedStr,
                            requestDateTime = reqDateFormatted,
                            requestId = reqId,
                            lookupMatch
                        }
                    });
                }

                return Results.Ok(new
                {
                    result = new
                    {
                        accountAssigned = assignedStr,
                        requestDateTime = reqDateFormatted,
                        requestId = reqId
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Błąd odczytu lokalnego dla {Date}. Przełączam na Fallback MF.", dateIso);
            }
        }

        // Fallback do oficjalnego API MF z buforowaniem w IMemoryCache
        string cacheKey = $"fb:{idType}:{identifier}:{bankAccount}:{rawDate}";
        if (_fallbackCache.TryGetValue(cacheKey, out string? cachedJson) && cachedJson is not null)
        {
            using JsonDocument cachedDocument = JsonDocument.Parse(cachedJson);
            var (cachedMfReqId, assignedStr, _) = ParseMfResponse(cachedDocument.RootElement);
            string auditReqId = Guid.NewGuid().ToString("N");

            // Każde sprawdzenie - nawet z cache - musi trafić do audytu z oznaczeniem fallbacku
            _auditChannel.Enqueue(new AuditLogEntry(
                auditReqId, DateTime.UtcNow.ToString("o"), dateIso, identifier, bankAccount, assignedStr, "MF_FALLBACK",
                MfRequestId: cachedMfReqId));

            return Results.Content(cachedJson, "application/json", statusCode: 200);
        }

        string url = $"api/check/{idType}/{identifier}/bank-account/{bankAccount}?date={dateIso}";
        using var requestTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        requestTimeoutCts.CancelAfter(_requestTimeout);
        CancellationToken requestCt = requestTimeoutCts.Token;
        var client = _httpClientFactory.CreateClient("MfApi");
        DateOnly serviceDay = _mfApiRequestBudget.GetServiceDay();
        try
        {
            if (!await _mfApiRequestBudget.TryAcquireAsync(MfApiRequestCategory.Check, serviceDay, requestCt))
            {
                return Results.Json(new
                {
                    code = "MF-API-QUOTA",
                    message = "Dzienny limit wywołań oficjalnego API MF został wyczerpany."
                }, statusCode: StatusCodes.Status429TooManyRequests);
            }

            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, requestCt);
            if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                try
                {
                    await _mfApiRequestBudget.MarkSearchAndCheckBlockedAsync(serviceDay, requestCt);
                }
                catch (MfApiRequestBudgetUnavailableException ex)
                {
                    _logger.LogError(ex, "Nie udało się zapisać blokady search/check po odpowiedzi 429 z API MF.");
                }
            }

            if (response.Content.Headers.ContentLength is long declaredLength
                && declaredLength > BoundedJsonResponseBody.DefaultMaxBytes)
            {
                throw new MfApiResponseTooLargeException(BoundedJsonResponseBody.DefaultMaxBytes);
            }

            await using Stream responseStream = await response.Content.ReadAsStreamAsync(requestCt);
            using BoundedJsonResponseBody body = await BoundedJsonResponseBody.ReadAsync(
                responseStream,
                response.Content.Headers.ContentEncoding,
                BoundedJsonResponseBody.DefaultMaxBytes,
                requestCt);
            using JsonDocument document = body.ParseJsonObjectOrArray();
            string content = body.GetJsonText();
            var (mfRequestId, accountAssigned, _) = ParseMfResponse(document.RootElement);

            if (response.IsSuccessStatusCode)
            {
                if (!IsValidCheckSuccessResponse(document.RootElement, accountAssigned))
                {
                    _logger.LogWarning("Oficjalne API MF zwróciło JSON o niezgodnym schemacie check: {Url}", url);
                    return Results.Json(new
                    {
                        code = "WL-500",
                        message = "Błąd komunikacji z bramką Ministerstwa Finansów."
                    }, statusCode: StatusCodes.Status502BadGateway);
                }

                string auditReqId = Guid.NewGuid().ToString("N");

                _fallbackCache.Set(cacheKey, content, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6),
                    Size = Math.Max(1, content.Length * sizeof(char))
                });

                _auditChannel.Enqueue(new AuditLogEntry(
                    auditReqId, DateTime.UtcNow.ToString("o"), dateIso, identifier, bankAccount, accountAssigned, "MF_FALLBACK",
                    MfRequestId: mfRequestId));
            }

            return Results.Content(content, "application/json", statusCode: (int)response.StatusCode);
        }
        catch (MfApiRequestBudgetUnavailableException ex)
        {
            _logger.LogError(ex, "Współdzielony licznik limitu API MF jest niedostępny.");
            return Results.Json(new
            {
                code = "MF-QUOTA-UNAVAILABLE",
                message = "Nie można bezpiecznie wykonać zapytania do oficjalnego API MF."
            }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex) when (ex is MfApiResponseTooLargeException or JsonException or InvalidDataException)
        {
            _logger.LogWarning(ex, "Odpowiedź check z API MF jest niepoprawna lub przekracza dozwolony rozmiar ({Url}).", url);
            return Results.Json(new
            {
                code = "WL-500",
                message = "Błąd komunikacji z bramką Ministerstwa Finansów."
            }, statusCode: StatusCodes.Status502BadGateway);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (requestTimeoutCts.IsCancellationRequested)
        {
            _logger.LogWarning("Przekroczono limit czasu zapytania do API MF ({Url}).", url);
            return Results.Json(new
            {
                code = "MF-TIMEOUT",
                message = "Oficjalne API MF nie odpowiedziało w wymaganym czasie."
            }, statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Połączenie z API MF zostało anulowane przed upływem skonfigurowanego limitu czasu ({Url}).", url);
            return Results.Json(new
            {
                code = "WL-500",
                message = "Błąd komunikacji z bramką Ministerstwa Finansów."
            }, statusCode: StatusCodes.Status502BadGateway);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Błąd komunikacji z oficjalnym API MF ({Url}).", url);
            return Results.Json(new
            {
                code = "WL-500",
                message = "Błąd komunikacji z bramką Ministerstwa Finansów."
            }, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static bool IsValidCheckSuccessResponse(JsonElement root, string accountAssigned)
    {
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("result", out JsonElement result)
            && result.ValueKind == JsonValueKind.Object
            && (accountAssigned.Equals("TAK", StringComparison.Ordinal) || accountAssigned.Equals("NIE", StringComparison.Ordinal));
    }

    private static (string RequestId, string AccountAssigned, string RequestDateTime) ParseMfResponse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("result", out JsonElement result)
            || result.ValueKind != JsonValueKind.Object)
            return ("", "", "");

        return (
            GetStringProperty(result, "requestId"),
            GetStringProperty(result, "accountAssigned"),
            GetStringProperty(result, "requestDateTime"));
    }

    private static string GetStringProperty(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    public void Dispose()
    {
        foreach (var s in _snapshots.Values) s.Dispose();
        _snapshots.Clear();
    }
}
