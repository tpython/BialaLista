namespace WhiteListApi.Services;

using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Globalization;
using System.Threading.Channels;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

public readonly record struct AuditLogEntry(
    string RequestId,
    string TimestampUtc,
    string QueryDate,
    string Identifier,
    string BankAccount,
    string AccountAssigned,
    string Source,
    string? Operation = null,
    int? StatusCode = null,
    string? MfRequestId = null);

public sealed class AuditLogChannelService : BackgroundService, IAuditLogSink
{
    private const int MaxStorageAttempts = 5;
    private const int MaxQueryDatePropertyLength = 128;
    private readonly Channel<AuditLogEntry> _channel;

    private readonly BlobContainerClient? _blobContainer;
    private readonly TableClient? _tableClient;
    private readonly ILogger<AuditLogChannelService> _logger;
    private readonly SemaphoreSlim _storageInitializationLock = new(1, 1);
    private volatile bool _storageInitialized;
    private long _failedStorageEntryCount;
    private long _droppedEntryCount;

    public AuditLogChannelService(
        IServiceProvider sp,
        ILogger<AuditLogChannelService> logger)
        : this(sp, logger, channelCapacity: 20_000)
    {
    }

    internal AuditLogChannelService(
        IServiceProvider sp,
        ILogger<AuditLogChannelService> logger,
        int channelCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channelCapacity);
        _channel = Channel.CreateBounded<AuditLogEntry>(
            new BoundedChannelOptions(channelCapacity) { FullMode = BoundedChannelFullMode.Wait });
        _blobContainer = sp.GetService<BlobContainerClient>();
        _tableClient = sp.GetService<TableClient>();
        _logger = logger;
    }

    public long DroppedEntryCount => Interlocked.Read(ref _droppedEntryCount);
    public long FailedStorageEntryCount => Interlocked.Read(ref _failedStorageEntryCount);

    public bool TryEnqueue(AuditLogEntry entry)
    {
        if (_channel.Writer.TryWrite(entry))
            return true;

        Interlocked.Increment(ref _droppedEntryCount);
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_blobContainer is null && _tableClient is null)
            _logger.LogWarning("Brak skonfigurowanego Blob i Table Storage dla audytu; wpisy audytowe nie będą utrwalane.");
        else
            await TryInitializeStorageBestEffortAsync(stoppingToken);

        var batch = new List<AuditLogEntry>(500);
        while (!stoppingToken.IsCancellationRequested)
        {
            bool retainBatchForShutdown = false;
            try
            {
                // Czekamy na pierwszy element w kanale
                if (!await _channel.Reader.WaitToReadAsync(stoppingToken))
                    break;

                while (batch.Count < 500 && _channel.Reader.TryRead(out var entry))
                {
                    batch.Add(entry);
                }

                // Krótkie okno (max 2s) na skumulowanie większej paczki, jeśli ruch jest powolny
                if (batch.Count < 100 && !stoppingToken.IsCancellationRequested)
                {
                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    delayCts.CancelAfter(TimeSpan.FromSeconds(2));
                    try
                    {
                        while (batch.Count < 500 && await _channel.Reader.WaitToReadAsync(delayCts.Token))
                        {
                            while (batch.Count < 500 && _channel.Reader.TryRead(out var extra))
                                batch.Add(extra);
                        }
                    }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                    {
                        // Upłynął limit 2s zbierania małej paczki, przechodzimy do wysyłki
                    }
                }

                if (batch.Count > 0)
                {
                    await FlushBatchAsync(batch, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                retainBatchForShutdown = true;
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Błąd podczas zapisu paczki logów audytowych.");
                RecordStorageFailure(batch.Count, ex);
            }
            finally
            {
                if (!retainBatchForShutdown)
                    batch.Clear();
            }
        }

        // Graceful Drain: opróżnienie pozostałych w kanale elementów przed zakończeniem pracy
        await DrainRemainingLogsAsync(batch);
    }

    private async Task TryInitializeStorageBestEffortAsync(CancellationToken ct)
    {
        try
        {
            await EnsureStorageInitializedAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Ostrzeżenie podczas inicjalizacji kontenera Blob lub Table Storage; ponowię przy zapisie paczki.");
        }
    }

    private async Task EnsureStorageInitializedAsync(CancellationToken ct)
    {
        if (_storageInitialized)
            return;

        await _storageInitializationLock.WaitAsync(ct);
        try
        {
            if (_storageInitialized)
                return;

            if (_blobContainer is not null)
                await _blobContainer.CreateIfNotExistsAsync(cancellationToken: ct);
            if (_tableClient is not null)
                await _tableClient.CreateIfNotExistsAsync(cancellationToken: ct);

            _storageInitialized = true;
        }
        finally
        {
            _storageInitializationLock.Release();
        }
    }

    private async Task FlushBatchAsync(List<AuditLogEntry> batch, CancellationToken ct)
    {
        if (batch.Count == 0)
            return;

        if (_blobContainer is null && _tableClient is null)
            return;

        await EnsureStorageInitializedAsync(ct);

        string? blobName = null;
        BinaryData? blobPayload = null;
        if (_blobContainer is not null)
        {
            var jsonLines = new StringBuilder(batch.Count * 160);
            foreach (AuditLogEntry entry in batch)
                jsonLines.AppendLine(JsonSerializer.Serialize(entry));

            string payload = jsonLines.ToString();
            string contentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
            DateTimeOffset timestamp = DateTimeOffset.TryParse(
                batch[0].TimestampUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out DateTimeOffset parsedTimestamp)
                ? parsedTimestamp.ToUniversalTime()
                : DateTimeOffset.UtcNow;
            blobName = $"audit/{timestamp:yyyyMMdd}/{contentHash}.jsonl";
            blobPayload = BinaryData.FromString(payload);
        }

        List<List<(AuditLogEntry Entry, string RowKey)>> tableBatches = _tableClient is null
            ? []
            : BuildTableBatches(batch);

        for (int attempt = 1; attempt <= MaxStorageAttempts; attempt++)
        {
            try
            {
                if (_blobContainer is not null && blobName is not null && blobPayload is not null)
                {
                    var blob = _blobContainer.GetBlobClient(blobName);
                    await blob.UploadAsync(blobPayload, overwrite: true, ct);
                }

                if (_tableClient is not null)
                {
                    foreach (List<(AuditLogEntry Entry, string RowKey)> rows in tableBatches)
                    {
                        var actions = new List<TableTransactionAction>(rows.Count);
                        foreach ((AuditLogEntry entry, string rowKey) in rows)
                        {
                            actions.Add(new TableTransactionAction(
                                TableTransactionActionType.UpsertReplace,
                                CreateTableEntity(entry, rowKey)));
                        }

                        await _tableClient.SubmitTransactionAsync(actions, ct);
                    }
                }

                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (attempt < MaxStorageAttempts)
                {
                    _logger.LogWarning(ex, "Nie udało się zapisać paczki audytu; ponowienie {Attempt}/{MaxAttempts}.", attempt, MaxStorageAttempts);
                    int delaySeconds = Math.Min(8, 1 << (attempt - 1));
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct);
                }
                else
                {
                    _logger.LogError(ex, "Odrzucam paczkę audytu po {Attempt} nieudanych próbach; konsument będzie kontynuował od kolejnej paczki.", attempt);
                    throw;
                }
            }
        }
    }

    private static List<List<(AuditLogEntry Entry, string RowKey)>> BuildTableBatches(List<AuditLogEntry> batch)
    {
        var result = new List<List<(AuditLogEntry Entry, string RowKey)>>();
        foreach (var partitionGroup in batch.GroupBy(GetAuditPartitionKey, StringComparer.Ordinal))
        {
            var seenRowKeys = new HashSet<string>(StringComparer.Ordinal);
            var rows = new List<(AuditLogEntry Entry, string RowKey)>();
            foreach (AuditLogEntry entry in partitionGroup)
            {
                string rowKey = entry.RequestId;
                int suffix = 0;
                while (!seenRowKeys.Add(rowKey))
                    rowKey = $"{entry.RequestId}_{++suffix}";
                rows.Add((entry, rowKey));
            }

            for (int offset = 0; offset < rows.Count; offset += 100)
            {
                result.Add(rows.GetRange(offset, Math.Min(100, rows.Count - offset)));
            }
        }

        return result;
    }

    private static TableEntity CreateTableEntity(AuditLogEntry item, string rowKey)
    {
        string queryDate = item.QueryDate ?? string.Empty;
        bool queryDateTruncated = queryDate.Length > MaxQueryDatePropertyLength;
        if (queryDateTruncated)
            queryDate = queryDate[..MaxQueryDatePropertyLength];

        var entity = new TableEntity(GetAuditPartitionKey(item), rowKey)
        {
            { "TimestampUtc", item.TimestampUtc },
            { "QueryDate", queryDate },
            { "QueryDateTruncated", queryDateTruncated },
            { "Identifier", item.Identifier },
            { "BankAccount", item.BankAccount },
            { "AccountAssigned", item.AccountAssigned },
            { "Source", item.Source }
        };
        if (item.Operation is not null)
            entity["Operation"] = item.Operation;
        if (item.StatusCode is int statusCode)
            entity["StatusCode"] = statusCode;
        if (item.MfRequestId is not null)
            entity["MfRequestId"] = item.MfRequestId;
        return entity;
    }

    private static string GetAuditPartitionKey(AuditLogEntry entry)
    {
        ReadOnlySpan<char> timestamp = entry.TimestampUtc.AsSpan();
        return timestamp.Length >= 10
            && DateOnly.TryParseExact(
                timestamp[..10],
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out DateOnly auditDay)
                ? auditDay.ToString("yyyyMMdd", CultureInfo.InvariantCulture)
                : "undated";
    }

    private async Task DrainRemainingLogsAsync(List<AuditLogEntry> pendingBatch)
    {
        using var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var drainBatch = new List<AuditLogEntry>(500);
        drainBatch.AddRange(pendingBatch);
        pendingBatch.Clear();

        while (true)
        {
            if (drainBatch.Count == 0)
            {
                if (!_channel.Reader.TryRead(out AuditLogEntry firstEntry))
                    break;
                drainBatch.Add(firstEntry);
            }

            while (drainBatch.Count < 500 && _channel.Reader.TryRead(out AuditLogEntry entry))
                drainBatch.Add(entry);

            try
            {
                await FlushBatchAsync(drainBatch, drainTimeout.Token);
            }
            catch (Exception ex)
            {
                RecordStorageFailure(drainBatch.Count, ex);
            }
            drainBatch.Clear();

            if (drainTimeout.IsCancellationRequested)
                break;
        }

        long remaining = 0;
        while (_channel.Reader.TryRead(out _))
            remaining++;
        if (remaining > 0)
        {
            Interlocked.Add(ref _failedStorageEntryCount, remaining);
            _logger.LogError("Zamknięcie kanału audytowego przerwało zapis {LostEntryCount} dodatkowych wpisów.", remaining);
        }
    }

    private void RecordStorageFailure(int count, Exception? exception)
    {
        if (count <= 0)
            return;

        long failed = Interlocked.Add(ref _failedStorageEntryCount, count);
        _logger.LogError(exception,
            "Trwały zapis audytu nie powiódł się dla {BatchEntryCount} wpisów. Łączna liczba wpisów bez potwierdzonego zapisu: {FailedStorageEntryCount}.",
            count,
            failed);
    }

    public override void Dispose()
    {
        _storageInitializationLock.Dispose();
        base.Dispose();
    }
}
