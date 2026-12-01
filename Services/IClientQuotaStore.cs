namespace WhiteListApi.Services;

public interface IClientQuotaStore
{
    ValueTask<bool> TryAcquireAsync(DateOnly serviceDay, string clientPartitionKey, int dailyLimit, CancellationToken ct);
}
