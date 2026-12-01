namespace WhiteListApi.Tests;

using System.Collections.Concurrent;
using WhiteListApi.Configuration;
using WhiteListApi.Services;
using Xunit;

public sealed class MfApiRequestBudgetTests
{
    [Fact]
    public async Task ConcurrentReservationsAcrossInstances_StopAtConfiguredLimit()
    {
        const int limit = 7;
        DateOnly day = new(2026, 11, 30);
        var store = new SharedCounterStore();
        var timeProvider = new FixedTimeProvider(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        var options = new MfApiProxyOptions { SearchDailyRequestLimit = limit };
        var firstInstance = new MfApiRequestBudget(store, options, timeProvider);
        var secondInstance = new MfApiRequestBudget(store, options, timeProvider);

        bool[] reservations = await Task.WhenAll(
            Enumerable.Range(0, 100)
                .Select(index => (index % 2 == 0 ? firstInstance : secondInstance).TryAcquireAsync(MfApiRequestCategory.Search, CancellationToken.None).AsTask()));

        Assert.Equal(limit, reservations.Count(acquired => acquired));
        Assert.Equal(limit, store.CountFor(day, MfApiRequestCategory.Search));
    }

    [Fact]
    public async Task UsesEuropeWarsawDateWhenUtcCrossesLocalMidnight()
    {
        var store = new SharedCounterStore();
        var options = new MfApiProxyOptions { SearchDailyRequestLimit = 10 };
        var beforeMidnight = new MfApiRequestBudget(
            store,
            options,
            new FixedTimeProvider(new DateTimeOffset(2026, 3, 28, 22, 59, 0, TimeSpan.Zero)));
        var afterMidnight = new MfApiRequestBudget(
            store,
            options,
            new FixedTimeProvider(new DateTimeOffset(2026, 3, 28, 23, 0, 0, TimeSpan.Zero)));

        Assert.True(await beforeMidnight.TryAcquireAsync(MfApiRequestCategory.Search, CancellationToken.None));
        Assert.True(await afterMidnight.TryAcquireAsync(MfApiRequestCategory.Search, CancellationToken.None));

        Assert.Equal(1, store.CountFor(new DateOnly(2026, 3, 28), MfApiRequestCategory.Search));
        Assert.Equal(1, store.CountFor(new DateOnly(2026, 3, 29), MfApiRequestCategory.Search));
    }

    [Fact]
    public async Task StoreFailureIsMappedToBudgetUnavailable()
    {
        var budget = new MfApiRequestBudget(
            new FailingStore(),
            new MfApiProxyOptions { SearchDailyRequestLimit = 10 },
            new FixedTimeProvider(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero)));

        await Assert.ThrowsAsync<MfApiRequestBudgetUnavailableException>(
            async () => await budget.TryAcquireAsync(MfApiRequestCategory.Search, CancellationToken.None));
    }

    [Fact]
    public async Task InMemoryStore_EnforcesLimitUnderConcurrency()
    {
        const int limit = 9;
        var store = new InMemoryMfApiRequestBudgetStore();
        DateOnly day = new(2026, 11, 30);

        bool[] reservations = await Task.WhenAll(
            Enumerable.Range(0, 100)
            .Select(_ => store.TryAcquireAsync(day, MfApiRequestCategory.Search, limit, CancellationToken.None).AsTask()));

        Assert.Equal(limit, reservations.Count(acquired => acquired));
    }

    [Fact]
    public async Task QuotaCategoriesHaveIndependentDailyLimits()
    {
        var store = new SharedCounterStore();
        var options = new MfApiProxyOptions
        {
            SearchDailyRequestLimit = 1,
            CheckDailyRequestLimit = 2,
            Wl2DailyRequestLimit = 2
        };
        var budget = new MfApiRequestBudget(
            store,
            options,
            new FixedTimeProvider(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero)));

        Assert.True(await budget.TryAcquireAsync(MfApiRequestCategory.Search, CancellationToken.None));
        Assert.False(await budget.TryAcquireAsync(MfApiRequestCategory.Search, CancellationToken.None));
        Assert.True(await budget.TryAcquireAsync(MfApiRequestCategory.Check, CancellationToken.None));
        Assert.True(await budget.TryAcquireAsync(MfApiRequestCategory.Check, CancellationToken.None));
        Assert.False(await budget.TryAcquireAsync(MfApiRequestCategory.Check, CancellationToken.None));
        Assert.True(await budget.TryAcquireAsync(MfApiRequestCategory.Wl2, CancellationToken.None));
        Assert.Equal(1, store.CountFor(new DateOnly(2026, 11, 30), MfApiRequestCategory.Search));
        Assert.Equal(2, store.CountFor(new DateOnly(2026, 11, 30), MfApiRequestCategory.Check));
        Assert.Equal(1, store.CountFor(new DateOnly(2026, 11, 30), MfApiRequestCategory.Wl2));
    }

    private sealed class SharedCounterStore : IMfApiRequestBudgetStore
    {
        private readonly object _sync = new();
        private readonly Dictionary<(DateOnly Day, MfApiRequestCategory Category), int> _counts = [];

        public ValueTask<bool> TryAcquireAsync(DateOnly day, MfApiRequestCategory category, int dailyLimit, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (_sync)
            {
                int current = _counts.GetValueOrDefault((day, category));
                if (current >= dailyLimit) return ValueTask.FromResult(false);
                _counts[(day, category)] = current + 1;
                return ValueTask.FromResult(true);
            }
        }

        public int CountFor(DateOnly day, MfApiRequestCategory category)
        {
            lock (_sync) return _counts.GetValueOrDefault((day, category));
        }
    }

    private sealed class FailingStore : IMfApiRequestBudgetStore
    {
        public ValueTask<bool> TryAcquireAsync(DateOnly day, MfApiRequestCategory category, int dailyLimit, CancellationToken ct)
            => ValueTask.FromException<bool>(new InvalidOperationException("store unavailable"));
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
