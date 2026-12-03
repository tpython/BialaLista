namespace WhiteListApi.Services;

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    private static readonly TimeZoneInfo PolandTimeZone = TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Warsaw", out var timeZone)
        ? timeZone
        : TimeZoneInfo.Local;

    private readonly ConcurrentDictionary<string, DaySnapshot> _snapshots = new();
    private readonly ConcurrentDictionary<string, InFlightFallbackLookup> _inFlightFallbackLookups = new(StringComparer.Ordinal);
    private readonly ReaderWriterLockSlim _snapshotLifetimeLock = new(LockRecursionPolicy.NoRecursion);
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _fallbackCache;
    private readonly AuditLogChannelService _auditChannel;
    private readonly IMfApiRequestBudget _mfApiRequestBudget;
    private readonly TimeSpan _requestTimeout;
    private readonly bool _includeLocalCheckMetadata;
    private readonly ILogger<MultiDayWhiteListManager> _logger;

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
        _includeLocalCheckMetadata = proxyOptions?.IncludeLocalCheckMetadata ?? true;
        _logger = logger;
    }

    public string[] GetLoadedDates() => [.. _snapshots.Keys];
    public bool HasDayLoaded(string rawDate) => _snapshots.ContainsKey(rawDate);

    public void RegisterOrUpdateDay(string dateIso, string binPath, int iterations, IEnumerable<string> masks)
        => RegisterOrUpdateDayCore(dateIso, binPath, iterations, masks, expectedHashCount: null);

    internal void RegisterOrUpdateDay(string dateIso, string binPath, int iterations, IEnumerable<string> masks, int expectedHashCount)
        => RegisterOrUpdateDayCore(dateIso, binPath, iterations, masks, expectedHashCount);

    private void RegisterOrUpdateDayCore(
        string dateIso,
        string binPath,
        int iterations,
        IEnumerable<string> masks,
        int? expectedHashCount)
    {
        string rawDate = dateIso.Replace("-", "");
        if (masks is null)
            throw new InvalidDataException("Metadane snapshotu nie zawierają listy masek.");

        var matcher = new VirtualAccountMaskMatcher(masks);
        var store = expectedHashCount is int expected
            ? new WhiteListBinaryStore(binPath, iterations, expected)
            : new WhiteListBinaryStore(binPath, iterations);
        var newSnapshot = new DaySnapshot(rawDate, store, matcher, binPath);

        _snapshotLifetimeLock.EnterWriteLock();
        try
        {
            if (_snapshots.TryGetValue(rawDate, out DaySnapshot? oldSnapshot))
            {
                _snapshots[rawDate] = newSnapshot;
                oldSnapshot.Dispose();
            }
            else
            {
                _snapshots[rawDate] = newSnapshot;
            }
        }
        finally
        {
            _snapshotLifetimeLock.ExitWriteLock();
        }
    }

    public void EnforceRetentionPolicy(DateTime currentPolishDate)
    {
        var allowedDates = new HashSet<string>(StringComparer.Ordinal)
        {
            currentPolishDate.ToString("yyyyMMdd"),
            currentPolishDate.AddDays(-1).ToString("yyyyMMdd"),
            currentPolishDate.AddDays(-2).ToString("yyyyMMdd")
        };

        _snapshotLifetimeLock.EnterWriteLock();
        try
        {
            foreach (var key in _snapshots.Keys)
            {
                if (!allowedDates.Contains(key) && _snapshots.TryRemove(key, out var oldSnapshot))
                {
                    oldSnapshot.Dispose();
                    FlatFileArtifactPaths artifacts = FlatFileArtifactPaths.FromBinaryPath(oldSnapshot.BinaryFilePath);
                    string metaPath = Path.ChangeExtension(oldSnapshot.BinaryFilePath, ".meta.json");
                    foreach (string artifactPath in new[]
                    {
                        oldSnapshot.BinaryFilePath,
                        artifacts.SuffixPath,
                        artifacts.OrderPath,
                        metaPath
                    })
                    {
                        try
                        {
                            if (File.Exists(artifactPath))
                                File.Delete(artifactPath);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            _logger.LogWarning(ex, "Nie można usunąć przeterminowanego artefaktu snapshotu {Path}.", artifactPath);
                        }
                    }
                }
            }
        }
        finally
        {
            _snapshotLifetimeLock.ExitWriteLock();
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
        LocalSnapshotCheckResult? localResult = TryCheckLocalSnapshot(
            rawDate, dateIso, identifier, bankAccount, idType, fallbackToNipOnly);
        if (localResult is not null)
        {
            _auditChannel.TryEnqueue(localResult.AuditEntry);
            return localResult.Response;
        }

        // Fallback do oficjalnego API MF z buforowaniem w IMemoryCache
        string cacheKey = $"fb:{idType}:{identifier}:{bankAccount}:{rawDate}";
        if (_fallbackCache.TryGetValue(cacheKey, out CachedCheckResult? cachedResult) && cachedResult is not null)
        {
            string requestId = CreateLocalRequestId();

            EnqueueFallbackCheckAudit(requestId, dateIso, identifier, bankAccount,
                cachedResult.AccountAssigned, StatusCodes.Status200OK, cachedResult.MfRequestId, "MF_CACHE");

            return Results.Ok(new
            {
                result = new
                {
                    accountAssigned = cachedResult.AccountAssigned,
                    requestDateTime = cachedResult.RequestDateTime,
                    requestId = cachedResult.MfRequestId
                }
            });
        }

        string url = $"api/check/{idType}/{identifier}/bank-account/{bankAccount}?date={dateIso}";
        string fallbackRequestId = Guid.NewGuid().ToString("N");
        InFlightFallbackLookup lookup = AcquireInFlightFallbackLookup(cacheKey, url, out bool isLeader);
        try
        {
            FallbackOutcome outcome = await lookup.Task.WaitAsync(ct);
            string auditSource = !isLeader && outcome.StatusCode == StatusCodes.Status200OK
                ? "MF_CACHE"
                : "MF_FALLBACK";
            EnqueueFallbackCheckAudit(
                fallbackRequestId,
                dateIso,
                identifier,
                bankAccount,
                outcome.AccountAssigned,
                outcome.StatusCode,
                outcome.MfRequestId,
                auditSource);

            return outcome.IsRawJson
                ? Results.Content(outcome.Body, "application/json", statusCode: outcome.StatusCode)
                : Results.Json(new { code = outcome.ErrorCode, message = outcome.ErrorMessage }, statusCode: outcome.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            EnqueueFallbackCheckAudit(fallbackRequestId, dateIso, identifier, bankAccount, "", 499, null);
            throw;
        }
        finally
        {
            lookup.ReleaseWaiter();
        }
    }

    private InFlightFallbackLookup AcquireInFlightFallbackLookup(string cacheKey, string url, out bool isLeader)
    {
        while (true)
        {
            if (_inFlightFallbackLookups.TryGetValue(cacheKey, out InFlightFallbackLookup? existing))
            {
                if (existing.TryAddWaiter())
                {
                    isLeader = false;
                    return existing;
                }

                // Existing entry is shutting down after its last waiter left; remove and retry.
                _inFlightFallbackLookups.TryRemove(new KeyValuePair<string, InFlightFallbackLookup>(cacheKey, existing));
                continue;
            }

            var created = new InFlightFallbackLookup(_requestTimeout);
            if (_inFlightFallbackLookups.TryAdd(cacheKey, created))
            {
                created.Start(async ct =>
                {
                    try
                    {
                        return await ExecuteMfFallbackRequestAsync(cacheKey, url, ct);
                    }
                    finally
                    {
                        _inFlightFallbackLookups.TryRemove(
                            new KeyValuePair<string, InFlightFallbackLookup>(cacheKey, created));
                    }
                });
                isLeader = true;
                return created;
            }
        }
    }

    private async Task<FallbackOutcome> ExecuteMfFallbackRequestAsync(
        string cacheKey,
        string url,
        CancellationToken requestCt)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("MfApi");
            DateOnly serviceDay = _mfApiRequestBudget.GetServiceDay();
            if (!await _mfApiRequestBudget.TryAcquireAsync(MfApiRequestCategory.Check, serviceDay, requestCt))
            {
                return FallbackOutcome.Error(
                    StatusCodes.Status429TooManyRequests,
                    "MF-API-QUOTA",
                    "Dzienny limit wywołań oficjalnego API MF został wyczerpany.");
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
            var (mfRequestId, accountAssigned, mfRequestDateTime) = ParseMfResponse(document.RootElement);

            if (response.IsSuccessStatusCode)
            {
                if (!IsValidCheckSuccessResponse(document.RootElement, accountAssigned, mfRequestId, mfRequestDateTime))
                {
                    _logger.LogWarning("Oficjalne API MF zwróciło JSON o niezgodnym schemacie check: {Url}", url);
                    return FallbackOutcome.Error(
                        StatusCodes.Status502BadGateway,
                        "MF-UPSTREAM-ERROR",
                        "Błąd komunikacji z bramką Ministerstwa Finansów.",
                        accountAssigned,
                        mfRequestId);
                }

                _fallbackCache.Set(cacheKey, new CachedCheckResult(accountAssigned, mfRequestId, mfRequestDateTime), new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6),
                    Size = Math.Max(1, (accountAssigned.Length + mfRequestId.Length + mfRequestDateTime.Length) * sizeof(char) + 32)
                });
            }

            return FallbackOutcome.Json((int)response.StatusCode, content, accountAssigned, mfRequestId);
        }
        catch (MfApiRequestBudgetUnavailableException ex)
        {
            _logger.LogError(ex, "Współdzielony licznik limitu API MF jest niedostępny.");
            return FallbackOutcome.Error(
                StatusCodes.Status503ServiceUnavailable,
                "MF-QUOTA-UNAVAILABLE",
                "Nie można bezpiecznie wykonać zapytania do oficjalnego API MF.");
        }
        catch (Exception ex) when (ex is MfApiResponseTooLargeException or JsonException or InvalidDataException)
        {
            _logger.LogWarning(ex, "Odpowiedź check z API MF jest niepoprawna lub przekracza dozwolony rozmiar ({Url}).", url);
            return FallbackOutcome.Error(
                StatusCodes.Status502BadGateway,
                "MF-UPSTREAM-ERROR",
                "Błąd komunikacji z bramką Ministerstwa Finansów.");
        }
        catch (OperationCanceledException) when (requestCt.IsCancellationRequested)
        {
            _logger.LogWarning("Przekroczono limit czasu zapytania do API MF ({Url}).", url);
            return FallbackOutcome.Error(
                StatusCodes.Status504GatewayTimeout,
                "MF-TIMEOUT",
                "Oficjalne API MF nie odpowiedziało w wymaganym czasie.");
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(ex, "Połączenie z API MF zostało anulowane przed upływem skonfigurowanego limitu czasu ({Url}).", url);
            return FallbackOutcome.Error(
                StatusCodes.Status502BadGateway,
                "MF-UPSTREAM-ERROR",
                "Błąd komunikacji z bramką Ministerstwa Finansów.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Błąd komunikacji z oficjalnym API MF ({Url}).", url);
            return FallbackOutcome.Error(
                StatusCodes.Status502BadGateway,
                "MF-UPSTREAM-ERROR",
                "Błąd komunikacji z bramką Ministerstwa Finansów.");
        }
    }

    private static bool IsValidCheckSuccessResponse(
        JsonElement root,
        string accountAssigned,
        string requestId,
        string requestDateTime)
    {
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("result", out JsonElement result)
            && result.ValueKind == JsonValueKind.Object
            && (accountAssigned.Equals("TAK", StringComparison.Ordinal) || accountAssigned.Equals("NIE", StringComparison.Ordinal))
            && !string.IsNullOrWhiteSpace(requestId)
            && !string.IsNullOrWhiteSpace(requestDateTime);
    }

    private void EnqueueFallbackCheckAudit(
        string requestId,
        string dateIso,
        string identifier,
        string bankAccount,
        string accountAssigned,
        int statusCode,
        string? mfRequestId,
        string source = "MF_FALLBACK")
    {
        _auditChannel.TryEnqueue(new AuditLogEntry(
            requestId,
            DateTime.UtcNow.ToString("o"),
            dateIso,
            identifier,
            bankAccount,
            accountAssigned,
            source,
            "CHECK",
            statusCode,
            mfRequestId));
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
        _snapshotLifetimeLock.EnterWriteLock();
        try
        {
            foreach (var snapshot in _snapshots.Values)
                snapshot.Dispose();
            _snapshots.Clear();
        }
        finally
        {
            _snapshotLifetimeLock.ExitWriteLock();
        }
        _snapshotLifetimeLock.Dispose();
    }

    private LocalSnapshotCheckResult? TryCheckLocalSnapshot(
        string rawDate,
        string dateIso,
        string identifier,
        string bankAccount,
        string idType,
        bool fallbackToNipOnly)
    {
        _snapshotLifetimeLock.EnterReadLock();
        try
        {
            // Plik płaski MF zawiera skróty dla NIP z rachunkiem (Data + NIP + NRB) i bez rachunku (Data + NIP).
            // Zapytania dla numeru REGON trafiają bezpośrednio do Fallbacku MF API.
            if (!idType.Equals("nip", StringComparison.OrdinalIgnoreCase)
                || !_snapshots.TryGetValue(rawDate, out DaySnapshot? snapshot))
                return null;

            Span<byte> fullHash = stackalloc byte[64];
            WhiteListHasher.ComputeFullHash(rawDate, identifier, bankAccount, fullHash, snapshot.BinaryStore.Iterations);
            WhiteListHashMatch accountMatch = snapshot.BinaryStore.MatchFullHash(fullHash);
            if (accountMatch != WhiteListHashMatch.Active)
            {
                WhiteListHashMatch maskMatch = snapshot.MaskMatcher.MatchAnyMask(
                    rawDate, identifier, bankAccount, snapshot.BinaryStore);
                if (maskMatch == WhiteListHashMatch.Active || accountMatch == WhiteListHashMatch.None)
                    accountMatch = maskMatch;
            }

            bool accountMatched = accountMatch != WhiteListHashMatch.None;
            WhiteListHashMatch nipOnlyMatch = WhiteListHashMatch.None;
            if (!accountMatched && fallbackToNipOnly)
            {
                WhiteListHasher.ComputeFullHash(
                    rawDate, identifier, ReadOnlySpan<char>.Empty, fullHash, snapshot.BinaryStore.Iterations);
                nipOnlyMatch = snapshot.BinaryStore.MatchFullHash(fullHash);
            }

            bool nipOnlyMatched = nipOnlyMatch != WhiteListHashMatch.None;
            WhiteListHashMatch resolvedStatus = accountMatched ? accountMatch : nipOnlyMatch;
            string? statusVat = resolvedStatus switch
            {
                WhiteListHashMatch.Active => "Czynny",
                WhiteListHashMatch.Exempt => "Zwolniony",
                _ => null
            };
            string assignedStr = accountMatched ? "TAK" : "NIE";
            string? lookupMatch = fallbackToNipOnly
                ? (accountMatched ? "ACCOUNT" : nipOnlyMatched ? "NIP_ONLY" : "NONE")
                : null;
            DateTime nowUtc = DateTime.UtcNow;
            string reqId = CreateLocalRequestId();
            var auditEntry = new AuditLogEntry(
                reqId, nowUtc.ToString("o"), dateIso, identifier, bankAccount, assignedStr, "LOCAL_BIN");

            string? requestDateTime = _includeLocalCheckMetadata
                ? TimeZoneInfo.ConvertTimeFromUtc(nowUtc, PolandTimeZone)
                    .ToString("dd-MM-yyyy HH:mm:ss", CultureInfo.InvariantCulture)
                : null;
            string? responseRequestId = _includeLocalCheckMetadata ? reqId : null;

            return new LocalSnapshotCheckResult(
                Results.Ok(new LocalCheckResponse(new LocalCheckResultPayload(
                    assignedStr,
                    lookupMatch,
                    statusVat,
                    requestDateTime,
                    responseRequestId))),
                auditEntry);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Błąd odczytu lokalnego dla {Date}. Przełączam na Fallback MF.", dateIso);
            return null;
        }
        finally
        {
            _snapshotLifetimeLock.ExitReadLock();
        }
    }

    private static string CreateLocalRequestId()
        => "L" + Guid.NewGuid().ToString("N")[..17];

    private sealed record CachedCheckResult(string AccountAssigned, string MfRequestId, string RequestDateTime);
    private sealed record LocalSnapshotCheckResult(IResult Response, AuditLogEntry AuditEntry);
    private sealed record LocalCheckResponse(
        [property: JsonPropertyName("result")] LocalCheckResultPayload Result);
    private sealed record LocalCheckResultPayload(
        [property: JsonPropertyName("accountAssigned")] string AccountAssigned,
        [property: JsonPropertyName("lookupMatch"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LookupMatch,
        [property: JsonPropertyName("statusVat"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StatusVat,
        [property: JsonPropertyName("requestDateTime"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestDateTime,
        [property: JsonPropertyName("requestId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestId);

    private sealed record FallbackOutcome(
        bool IsRawJson,
        int StatusCode,
        string Body,
        string ErrorCode,
        string ErrorMessage,
        string AccountAssigned,
        string? MfRequestId)
    {
        public static FallbackOutcome Json(int statusCode, string body, string accountAssigned, string? mfRequestId)
            => new(true, statusCode, body, string.Empty, string.Empty, accountAssigned, mfRequestId);

        public static FallbackOutcome Error(
            int statusCode,
            string errorCode,
            string errorMessage,
            string accountAssigned = "",
            string? mfRequestId = null)
            => new(false, statusCode, string.Empty, errorCode, errorMessage, accountAssigned, mfRequestId);
    }

    private sealed class InFlightFallbackLookup
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _cts;
        private readonly TaskCompletionSource<FallbackOutcome> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _completed;
        private int _waiters = 1;

        public InFlightFallbackLookup(TimeSpan timeout)
        {
            _cts = new CancellationTokenSource(timeout);
        }

        public Task<FallbackOutcome> Task => _tcs.Task;

        public void Start(Func<CancellationToken, Task<FallbackOutcome>> work)
        {
            _ = ExecuteAsync(work);
        }

        private async Task ExecuteAsync(Func<CancellationToken, Task<FallbackOutcome>> work)
        {
            try
            {
                FallbackOutcome outcome = await work(_cts.Token);
                _tcs.TrySetResult(outcome);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                _tcs.TrySetCanceled(_cts.Token);
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
            finally
            {
                lock (_sync)
                {
                    _completed = true;
                    _cts.Dispose();
                }
            }
        }

        public bool TryAddWaiter()
        {
            while (true)
            {
                int current = Volatile.Read(ref _waiters);
                if (current <= 0)
                    return false;
                if (Interlocked.CompareExchange(ref _waiters, current + 1, current) == current)
                    return true;
            }
        }

        public void ReleaseWaiter()
        {
            if (Interlocked.Decrement(ref _waiters) == 0)
            {
                lock (_sync)
                {
                    if (!_completed)
                        _cts.Cancel();
                }
            }
        }
    }
}
