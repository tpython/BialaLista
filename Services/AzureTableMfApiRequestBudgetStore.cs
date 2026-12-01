namespace WhiteListApi.Services;

using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Data.Tables;

public sealed class AzureTableMfApiRequestBudgetStore(TableClient tableClient) : IMfApiRequestBudgetStore, IClientQuotaStore, IDisposable
{
    private const int MaxConflictRetries = 32;
    private const string SearchAndCheckBlockRowKey = "search-check-block";
    private readonly SemaphoreSlim _tableInitialization = new(1, 1);
    private volatile bool _tableInitialized;

    public async ValueTask<bool> TryAcquireAsync(DateOnly day, MfApiRequestCategory category, int dailyLimit, CancellationToken ct)
    {
        string rowKey = GetRowKey(category);
        return await TryAcquireCounterAsync(day, rowKey, dailyLimit,
            category is MfApiRequestCategory.Search or MfApiRequestCategory.Check, ct);
    }

    public ValueTask<bool> TryAcquireAsync(DateOnly serviceDay, string clientPartitionKey, int dailyLimit, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientPartitionKey);
        byte[] keyBytes = Encoding.UTF8.GetBytes(clientPartitionKey);
        string rowKey = "client-" + Convert.ToHexString(SHA256.HashData(keyBytes));
        return TryAcquireCounterAsync(serviceDay, rowKey, dailyLimit, checkSearchAndCheckBlock: false, ct);
    }

    private async ValueTask<bool> TryAcquireCounterAsync(
        DateOnly day,
        string rowKey,
        int dailyLimit,
        bool checkSearchAndCheckBlock,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dailyLimit);
        await EnsureTableExistsAsync(ct);
        string partitionKey = day.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

        if (checkSearchAndCheckBlock)
        {
            var block = await tableClient.GetEntityIfExistsAsync<TableEntity>(partitionKey, SearchAndCheckBlockRowKey, cancellationToken: ct);
            if (block.HasValue)
                return false;
        }

        for (int attempt = 0; attempt < MaxConflictRetries; attempt++)
        {
            var response = await tableClient.GetEntityIfExistsAsync<TableEntity>(partitionKey, rowKey, cancellationToken: ct);
            TableEntity? entity = response.Value;
            if (entity is null)
            {
                var newEntity = new TableEntity(partitionKey, rowKey) { ["Count"] = 1 };
                try
                {
                    await tableClient.AddEntityAsync(newEntity, ct);
                    return true;
                }
                catch (RequestFailedException ex) when (ex.Status == 409)
                {
                    await DelayBeforeRetryAsync(attempt, ct);
                    continue;
                }
            }

            int current = entity.GetInt32("Count") ?? 0;
            if (current >= dailyLimit)
                return false;

            entity["Count"] = current + 1;
            try
            {
                await tableClient.UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace, ct);
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status is 404 or 412)
            {
                // Inny proces utworzył lub zmienił licznik; pobierz aktualną wartość i spróbuj ponownie.
                await DelayBeforeRetryAsync(attempt, ct);
            }
        }

        throw new InvalidOperationException("Nie udało się atomowo zarezerwować limitu API MF po ponowieniach konfliktu.");
    }

    public async ValueTask BlockSearchAndCheckAsync(DateOnly day, CancellationToken ct)
    {
        await EnsureTableExistsAsync(ct);
        string partitionKey = day.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
        var entity = new TableEntity(partitionKey, SearchAndCheckBlockRowKey)
        {
            ["BlockedAtUtc"] = DateTimeOffset.UtcNow
        };

        try
        {
            await tableClient.AddEntityAsync(entity, ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            // Blokada dla tego dnia już istnieje.
        }
    }

    private async Task EnsureTableExistsAsync(CancellationToken ct)
    {
        if (_tableInitialized)
            return;

        await _tableInitialization.WaitAsync(ct);
        try
        {
            if (_tableInitialized)
                return;

            await tableClient.CreateIfNotExistsAsync(ct);
            _tableInitialized = true;
        }
        finally
        {
            _tableInitialization.Release();
        }
    }

    private static Task DelayBeforeRetryAsync(int attempt, CancellationToken ct)
    {
        int backoffMilliseconds = Math.Min(200, 5 * (1 << Math.Min(attempt, 5)));
        int jitterMilliseconds = Random.Shared.Next(0, 26);
        return Task.Delay(TimeSpan.FromMilliseconds(backoffMilliseconds + jitterMilliseconds), ct);
    }

    private static string GetRowKey(MfApiRequestCategory category) => category switch
    {
        MfApiRequestCategory.Search => "search",
        MfApiRequestCategory.Check => "check",
        MfApiRequestCategory.Wl2 => "wl2",
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Nieznana kategoria limitu API MF.")
    };

    public void Dispose() => _tableInitialization.Dispose();
}
