namespace WhiteListApi.Services;

using System.Globalization;
using Azure.Storage.Blobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SharpCompress.Archives;
using WhiteListApi.Storage;

public sealed class WhiteListSyncBackgroundService : BackgroundService
{
    private static readonly TimeSpan TemporaryArtifactMaxAge = TimeSpan.FromDays(5);
    private static readonly string[] LocalArtifactSuffixes =
    [
        ".meta.json", ".blob-pending", ".7z.tmp", ".suffix.bin.tmp", ".order.bin.tmp",
        ".bin.tmp", ".suffix.bin", ".order.bin", ".bin"
    ];

    private readonly MultiDayWhiteListManager _manager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly BlobContainerClient? _blobContainer;
    private readonly ILogger<WhiteListSyncBackgroundService> _logger;
    private readonly string _dataDir;
    private readonly TimeZoneInfo _polandTz;

    public WhiteListSyncBackgroundService(
        MultiDayWhiteListManager manager,
        IHttpClientFactory httpClientFactory,
        IServiceProvider sp,
        ILogger<WhiteListSyncBackgroundService> logger)
    {
        _manager = manager;
        _httpClientFactory = httpClientFactory;
        _blobContainer = sp.GetService<BlobContainerClient>();
        _logger = logger;
        _dataDir = Path.Combine(Path.GetTempPath(), "whitelist_data");
        Directory.CreateDirectory(_dataDir);
        _polandTz = TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Warsaw", out var tz) ? tz : TimeZoneInfo.Local;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (_blobContainer is not null)
        {
            try { await _blobContainer.CreateIfNotExistsAsync(cancellationToken: stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "Ostrzeżenie podczas inicjalizacji kontenera Blob."); }
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            bool success = await SyncLastThreeDaysAsync(stoppingToken);
            if (success)
            {
                DateTime nowInPoland = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _polandTz);
                DateTime nextRun = nowInPoland.Date.AddDays(1).AddMinutes(5);
                TimeSpan delay = nextRun - nowInPoland;
                await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromMinutes(5), stoppingToken);
            }
            else
            {
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            }
        }
    }

    public async Task<bool> SyncLastThreeDaysAsync(CancellationToken ct)
    {
        DateTime nowPl = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _polandTz);
        bool allOk = true;

        // Zwolnij snapshot, który wypadł z trzydniowego okna, przed mapowaniem nowego dnia.
        // Przy zmianie daty nie utrzymujemy przejściowo czterech pełnych indeksów.
        _manager.EnforceRetentionPolicy(nowPl);

        for (int i = 0; i < 3; i++)
        {
            string dateIso = nowPl.AddDays(-i).ToString("yyyy-MM-dd");
            string rawDate = dateIso.Replace("-", "");
            if (_manager.HasDayLoaded(rawDate))
            {
                if (!await TryCompletePendingBlobUploadAsync(rawDate, ct))
                    allOk = false;
                continue;
            }

            bool loaded = await TryLoadDayAsync(dateIso, rawDate, ct);
            if (!loaded) allOk = false;
        }

        _manager.EnforceRetentionPolicy(nowPl);
        CleanupStaleLocalArtifacts(nowPl);
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        return allOk;
    }

    private void CleanupStaleLocalArtifacts(DateTime currentPolishDate)
    {
        DateTime cutoffUtc = DateTime.UtcNow - TemporaryArtifactMaxAge;
        HashSet<string> retainedDates = GetRetainedSnapshotDates(currentPolishDate);
        var loadedDates = new HashSet<string>(_manager.GetLoadedDates(), StringComparer.Ordinal);
        int deletedCount = 0;

        try
        {
            foreach (string filePath in Directory.EnumerateFiles(_dataDir, "*", SearchOption.TopDirectoryOnly))
            {
                string fileName = Path.GetFileName(filePath);
                string? suffix = LocalArtifactSuffixes.FirstOrDefault(candidate =>
                    fileName.EndsWith(candidate, StringComparison.Ordinal));
                if (suffix is null)
                    continue;

                string rawDate = fileName[..^suffix.Length];
                if (rawDate.Length != 8 || !DateOnly.TryParseExact(
                        rawDate,
                        "yyyyMMdd",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out _))
                    continue;

                bool isSnapshotArtifact = IsSnapshotArtifactSuffix(suffix);
                if (isSnapshotArtifact && loadedDates.Contains(rawDate))
                    continue;

                bool expiredSnapshotArtifact = IsExpiredSnapshotArtifact(suffix, rawDate, retainedDates);
                if (isSnapshotArtifact && !expiredSnapshotArtifact)
                    continue;

                try
                {
                    if (!expiredSnapshotArtifact && File.GetLastWriteTimeUtc(filePath) >= cutoffUtc)
                        continue;

                    File.Delete(filePath);
                    deletedCount++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Nie można usunąć starego lokalnego pliku danych {Path}.", filePath);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Nie można przeskanować lokalnego katalogu danych {DataDir}.", _dataDir);
        }

        if (deletedCount > 0)
            _logger.LogInformation("Usunięto {Count} starych lokalnych plików danych listy VAT.", deletedCount);
    }

    internal static HashSet<string> GetRetainedSnapshotDates(DateTime currentPolishDate)
    {
        var dates = new HashSet<string>(StringComparer.Ordinal);
        for (int offset = 0; offset < 3; offset++)
        {
            dates.Add(currentPolishDate.Date.AddDays(-offset).ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        }
        return dates;
    }

    internal static bool IsExpiredSnapshotArtifact(
        string suffix,
        string rawDate,
        IReadOnlySet<string> retainedDates)
        => IsSnapshotArtifactSuffix(suffix)
            && DateOnly.TryParseExact(rawDate, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            && !retainedDates.Contains(rawDate);

    private static bool IsSnapshotArtifactSuffix(string suffix)
        => suffix is ".bin" or ".suffix.bin" or ".order.bin" or ".meta.json" or ".blob-pending";

    public async Task<bool> TryLoadDayAsync(string dateIso, string rawDate, CancellationToken ct)
    {
        string finalBinPath = Path.Combine(_dataDir, $"{rawDate}.bin");
        FlatFileArtifactPaths finalArtifacts = FlatFileArtifactPaths.FromBinaryPath(finalBinPath);
        string localMetaPath = Path.Combine(_dataDir, $"{rawDate}.meta.json");
        string pendingBlobPath = Path.Combine(_dataDir, $"{rawDate}.blob-pending");
        string temp7z = Path.Combine(_dataDir, $"{rawDate}.7z.tmp");
        string tempBin = Path.Combine(_dataDir, $"{rawDate}.bin.tmp");
        FlatFileArtifactPaths tempArtifacts = FlatFileArtifactPaths.FromBinaryPath(tempBin);

        try
        {
            if (File.Exists(finalBinPath) && File.Exists(finalArtifacts.SuffixPath)
                && File.Exists(finalArtifacts.OrderPath) && File.Exists(localMetaPath))
            {
                ParsedFlatFileMetadata? localMeta = null;
                try
                {
                    string metaJson = await File.ReadAllTextAsync(localMetaPath, ct);
                    localMeta = System.Text.Json.JsonSerializer.Deserialize<ParsedFlatFileMetadata>(metaJson)
                        ?? throw new InvalidDataException("Lokalne metadane snapshotu są puste.");
                    FlatFileMetadataValidator.Validate(localMeta, rawDate);
                    await FlatFileChecksumValidator.VerifyBinaryFileAsync(finalBinPath, localMeta.BinarySha512, ct);
                    await FlatFileChecksumValidator.VerifyBinaryFileAsync(finalArtifacts.SuffixPath, localMeta.SuffixSha512, ct);
                    await FlatFileChecksumValidator.VerifyBinaryFileAsync(finalArtifacts.OrderPath, localMeta.OrderSha512, ct);
                    using var validationStore = new WhiteListBinaryStore(finalBinPath, localMeta.Iterations, localMeta.TotalHashesCount);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    localMeta = null;
                    _logger.LogWarning(ex, "Błąd odczytu lokalnego pliku meta dla {Date}.", dateIso);
                }

                if (localMeta is not null)
                {
                    string? pendingState = _blobContainer is not null && File.Exists(pendingBlobPath)
                        ? await File.ReadAllTextAsync(pendingBlobPath, ct)
                        : null;
                    if (pendingState is null || pendingState == "ready")
                    {
                        _manager.RegisterOrUpdateDay(
                            dateIso, finalBinPath, localMeta.Iterations, localMeta.Masks, localMeta.TotalHashesCount);
                        if (pendingState == "ready")
                            return await TryCompletePendingBlobUploadAsync(rawDate, ct);
                        return true;
                    }

                    _logger.LogWarning("Lokalny snapshot dnia {Date} był w trakcie zapisu; pobieram go ponownie z MF.", dateIso);
                }
            }

            if (_blobContainer is not null && !File.Exists(pendingBlobPath))
            {
                try
                {
                    var binBlob = _blobContainer.GetBlobClient($"{rawDate}.bin");
                    var suffixBlob = _blobContainer.GetBlobClient($"{rawDate}.suffix.bin");
                    var orderBlob = _blobContainer.GetBlobClient($"{rawDate}.order.bin");
                    var metaBlob = _blobContainer.GetBlobClient($"{rawDate}.meta.json");
                    if (await binBlob.ExistsAsync(ct) && await suffixBlob.ExistsAsync(ct)
                        && await orderBlob.ExistsAsync(ct) && await metaBlob.ExistsAsync(ct))
                    {
                        try
                        {
                            await binBlob.DownloadToAsync(finalBinPath, ct);
                            await suffixBlob.DownloadToAsync(finalArtifacts.SuffixPath, ct);
                            await orderBlob.DownloadToAsync(finalArtifacts.OrderPath, ct);
                            var metaDownload = await metaBlob.DownloadContentAsync(ct);
                            var meta = metaDownload.Value.Content.ToObjectFromJson<ParsedFlatFileMetadata>();
                            if (meta is null)
                                throw new InvalidDataException("Metadane snapshotu w Blob Storage są puste.");

                            FlatFileMetadataValidator.Validate(meta, rawDate);
                            await FlatFileChecksumValidator.VerifyBinaryFileAsync(finalBinPath, meta.BinarySha512, ct);
                            await FlatFileChecksumValidator.VerifyBinaryFileAsync(finalArtifacts.SuffixPath, meta.SuffixSha512, ct);
                            await FlatFileChecksumValidator.VerifyBinaryFileAsync(finalArtifacts.OrderPath, meta.OrderSha512, ct);
                            using (var validationStore = new WhiteListBinaryStore(finalBinPath, meta.Iterations, meta.TotalHashesCount)) { }
                            await File.WriteAllTextAsync(localMetaPath, metaDownload.Value.Content.ToString(), ct);
                            _manager.RegisterOrUpdateDay(dateIso, finalBinPath, meta.Iterations, meta.Masks, meta.TotalHashesCount);
                            return true;
                        }
                        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException)
                        {
                            _logger.LogWarning(ex, "Odrzucono niekompletny snapshot dnia {Date} z Blob Storage; pobieram plik źródłowy MF.", dateIso);
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning("Timeout podczas odczytu snapshotu {Date} z Blob Storage; próbuję pobrać go z MF.", dateIso);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Nie można odczytać snapshotu {Date} z Blob Storage; próbuję pobrać go z MF.", dateIso);
                }
            }

            var client = _httpClientFactory.CreateClient("MfFlatFile");
            string flatFileUrl = "https://plikplaski.mf.gov.pl/pliki/" + rawDate + ".7z";
            if (!await DownloadFlatFileArchiveAsync(client, flatFileUrl, temp7z, ct))
            {
                _logger.LogWarning("Nie udało się pobrać archiwum MF dla dnia {Date} przed upływem limitu czasu.", dateIso);
                return false;
            }

            ParsedFlatFileMetadata newMeta;
            using (var archive = ArchiveFactory.OpenArchive(temp7z))
            {
                var entries = archive.Entries.Where(e => !e.IsDirectory).ToArray();
                var entry = entries.FirstOrDefault(e => e.Key?.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ?? false)
                    ?? throw new InvalidOperationException($"Nie odnaleziono pliku JSON w archiwum {temp7z}.");
                string jsonEntryKey = entry.Key
                    ?? throw new InvalidDataException("Wpis JSON w archiwum MF nie ma nazwy.");
                var checksumEntry = entries.FirstOrDefault(e => string.Equals(
                    e.Key, jsonEntryKey + ".sha512sum", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("Archiwum MF nie zawiera sumy kontrolnej pliku JSON.");

                await using (var jsonStream = entry.OpenEntryStream())
                    newMeta = await FlatFileStreamParser.ParseAndConvertAsync(jsonStream, tempBin, ct);
                await using var checksumStream = checksumEntry.OpenEntryStream();
                await FlatFileChecksumValidator.VerifyArchiveChecksumAsync(
                    checksumStream,
                    Path.GetFileName(jsonEntryKey) ?? throw new InvalidDataException("Nie można określić nazwy pliku JSON."),
                    newMeta.SourceSha512 ?? throw new InvalidDataException("Nie wyliczono sumy SHA-512 pliku JSON."),
                    ct);
            }

            FlatFileMetadataValidator.Validate(newMeta, rawDate);
            await FlatFileChecksumValidator.VerifyBinaryFileAsync(tempBin, newMeta.BinarySha512, ct);
            await FlatFileChecksumValidator.VerifyBinaryFileAsync(tempArtifacts.SuffixPath, newMeta.SuffixSha512, ct);
            await FlatFileChecksumValidator.VerifyBinaryFileAsync(tempArtifacts.OrderPath, newMeta.OrderSha512, ct);
            using (var validationStore = new WhiteListBinaryStore(tempBin, newMeta.Iterations, newMeta.TotalHashesCount)) { }
            if (_blobContainer is not null)
                await File.WriteAllTextAsync(pendingBlobPath, "prepared", ct);

            File.Delete(temp7z);
            File.Move(tempBin, finalBinPath, overwrite: true);
            File.Move(tempArtifacts.SuffixPath, finalArtifacts.SuffixPath, overwrite: true);
            File.Move(tempArtifacts.OrderPath, finalArtifacts.OrderPath, overwrite: true);
            await File.WriteAllTextAsync(localMetaPath, System.Text.Json.JsonSerializer.Serialize(newMeta), ct);

            if (_blobContainer is not null)
                await File.WriteAllTextAsync(pendingBlobPath, "ready", ct);

            _manager.RegisterOrUpdateDay(dateIso, finalBinPath, newMeta.Iterations, newMeta.Masks, newMeta.TotalHashesCount);
            if (_blobContainer is not null)
                return await TryCompletePendingBlobUploadAsync(rawDate, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Błąd synchronizacji pliku dla dnia {Date}", dateIso);
            return false;
        }
        finally
        {
            if (File.Exists(temp7z)) try { File.Delete(temp7z); } catch { }
            if (File.Exists(tempBin)) try { File.Delete(tempBin); } catch { }
            if (File.Exists(tempArtifacts.SuffixPath)) try { File.Delete(tempArtifacts.SuffixPath); } catch { }
            if (File.Exists(tempArtifacts.OrderPath)) try { File.Delete(tempArtifacts.OrderPath); } catch { }
        }
    }

    internal static async Task<bool> DownloadFlatFileArchiveAsync(
        HttpClient client,
        string flatFileUrl,
        string destinationPath,
        CancellationToken ct)
    {
        using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        TimeSpan timeout = client.Timeout == Timeout.InfiniteTimeSpan
            ? TimeSpan.FromMinutes(10)
            : client.Timeout;
        downloadCts.CancelAfter(timeout);

        try
        {
            using var response = await client.GetAsync(
                flatFileUrl, HttpCompletionOption.ResponseHeadersRead, downloadCts.Token);
            if (!response.IsSuccessStatusCode)
                return false;

            await using var file = new FileStream(
                destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            await response.Content.CopyToAsync(file, downloadCts.Token);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try
            {
                if (File.Exists(destinationPath))
                    File.Delete(destinationPath);
            }
            catch { }
            return false;
        }
    }

    private async Task<bool> TryCompletePendingBlobUploadAsync(string rawDate, CancellationToken ct)
    {
        if (_blobContainer is null)
            return true;

        string pendingBlobPath = Path.Combine(_dataDir, rawDate + ".blob-pending");
        try
        {
            if (!File.Exists(pendingBlobPath)
                || !string.Equals(await File.ReadAllTextAsync(pendingBlobPath, ct), "ready", StringComparison.Ordinal))
            {
                return true;
            }

            string finalBinPath = Path.Combine(_dataDir, rawDate + ".bin");
            FlatFileArtifactPaths artifacts = FlatFileArtifactPaths.FromBinaryPath(finalBinPath);
            string localMetaPath = Path.Combine(_dataDir, rawDate + ".meta.json");
            await UploadArtifactsToBlobAsync(rawDate, finalBinPath, artifacts, localMetaPath, ct);
            File.Delete(pendingBlobPath);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Snapshot dnia {Date} pozostaje dostępny lokalnie; ponowię upload do Blob Storage.", rawDate);
            return false;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Timeout uploadu snapshotu dnia {Date}; pozostawiam go dostępnego lokalnie.", rawDate);
            return false;
        }
    }

    private async Task UploadArtifactsToBlobAsync(
        string rawDate,
        string binPath,
        FlatFileArtifactPaths artifacts,
        string metaPath,
        CancellationToken ct)
    {
        await _blobContainer!.GetBlobClient($"{rawDate}.bin").UploadAsync(binPath, overwrite: true, ct);
        await _blobContainer.GetBlobClient($"{rawDate}.suffix.bin").UploadAsync(artifacts.SuffixPath, overwrite: true, ct);
        await _blobContainer.GetBlobClient($"{rawDate}.order.bin").UploadAsync(artifacts.OrderPath, overwrite: true, ct);
        await _blobContainer.GetBlobClient($"{rawDate}.meta.json").UploadAsync(metaPath, overwrite: true, ct);
    }
}
