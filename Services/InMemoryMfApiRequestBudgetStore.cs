namespace WhiteListApi.Services;

public sealed class InMemoryMfApiRequestBudgetStore : IMfApiRequestBudgetStore, IClientQuotaStore
{
    private readonly object _sync = new();
    private readonly Dictionary<(DateOnly Day, MfApiRequestCategory Category), int> _counts = [];
    private readonly Dictionary<(DateOnly Day, string ClientPartitionKey), int> _clientCounts = [];
    private readonly HashSet<DateOnly> _blockedSearchAndCheckDays = [];

    public ValueTask<bool> TryAcquireAsync(DateOnly day, MfApiRequestCategory category, int dailyLimit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            foreach ((DateOnly Day, MfApiRequestCategory Category) oldKey in _counts.Keys.Where(key => key.Day < day.AddDays(-2)).ToArray())
            {
                _counts.Remove(oldKey);
            }
            foreach ((DateOnly Day, string ClientPartitionKey) oldKey in _clientCounts.Keys.Where(key => key.Day < day.AddDays(-2)).ToArray())
            {
                _clientCounts.Remove(oldKey);
            }
            _blockedSearchAndCheckDays.RemoveWhere(blockedDay => blockedDay < day.AddDays(-2));

            if (category is MfApiRequestCategory.Search or MfApiRequestCategory.Check
                && _blockedSearchAndCheckDays.Contains(day))
            {
                return ValueTask.FromResult(false);
            }

            var key = (day, category);
            int current = _counts.GetValueOrDefault(key);
            if (current >= dailyLimit)
                return ValueTask.FromResult(false);

            _counts[key] = current + 1;
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask<bool> TryAcquireAsync(DateOnly serviceDay, string clientPartitionKey, int dailyLimit, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientPartitionKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dailyLimit);
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            foreach ((DateOnly Day, string ClientPartitionKey) oldKey in _clientCounts.Keys.Where(key => key.Day < serviceDay.AddDays(-2)).ToArray())
                _clientCounts.Remove(oldKey);

            var key = (serviceDay, clientPartitionKey);
            int current = _clientCounts.GetValueOrDefault(key);
            if (current >= dailyLimit)
                return ValueTask.FromResult(false);

            _clientCounts[key] = current + 1;
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask BlockSearchAndCheckAsync(DateOnly day, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_sync)
        {
            _blockedSearchAndCheckDays.Add(day);
        }
        return ValueTask.CompletedTask;
    }
}
