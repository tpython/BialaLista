namespace WhiteListApi.Services;

using WhiteListApi.Configuration;

public sealed class MfApiRequestBudget : IMfApiRequestBudget
{
    private readonly IMfApiRequestBudgetStore _store;
    private readonly MfApiProxyOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly TimeZoneInfo _polandTimeZone;
    private readonly object _blockSync = new();
    private readonly HashSet<DateOnly> _localSearchAndCheckBlocks = [];
    public MfApiRequestBudget(
        IMfApiRequestBudgetStore store,
        MfApiProxyOptions options,
        TimeProvider timeProvider)
    {
        _store = store;
        _options = options;
        _timeProvider = timeProvider;
        _polandTimeZone = TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Warsaw", out var timeZone)
            ? timeZone
            : TimeZoneInfo.Local;
    }

    public async ValueTask<bool> TryAcquireAsync(MfApiRequestCategory category, CancellationToken ct)
        => await TryAcquireAsync(category, GetServiceDay(), ct);

    public async ValueTask<bool> TryAcquireAsync(MfApiRequestCategory category, DateOnly serviceDay, CancellationToken ct)
    {
        int dailyLimit = category switch
        {
            MfApiRequestCategory.Search => _options.SearchDailyRequestLimit,
            MfApiRequestCategory.Check => _options.CheckDailyRequestLimit,
            MfApiRequestCategory.Wl2 => _options.Wl2DailyRequestLimit,
            _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Nieznana kategoria limitu API MF.")
        };

        if (category is MfApiRequestCategory.Search or MfApiRequestCategory.Check && IsLocallyBlocked(serviceDay))
            return false;

        try
        {
            return await _store.TryAcquireAsync(serviceDay, category, dailyLimit, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new MfApiRequestBudgetUnavailableException("Współdzielony licznik limitu API MF jest niedostępny.", ex);
        }
    }

    public ValueTask MarkSearchAndCheckBlockedAsync(CancellationToken ct)
        => MarkSearchAndCheckBlockedAsync(GetServiceDay(), ct);

    public async ValueTask MarkSearchAndCheckBlockedAsync(DateOnly serviceDay, CancellationToken ct)
    {
        lock (_blockSync)
        {
            _localSearchAndCheckBlocks.RemoveWhere(day => day < serviceDay.AddDays(-2));
            _localSearchAndCheckBlocks.Add(serviceDay);
        }

        Exception? lastFailure = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await _store.BlockSearchAndCheckAsync(serviceDay, ct);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastFailure = ex;
                if (attempt < 2)
                    await Task.Delay(TimeSpan.FromMilliseconds(50 * (attempt + 1)), ct);
            }
        }

        throw new MfApiRequestBudgetUnavailableException(
            "Nie udało się zapisać blokady metod search/check dla API MF po ponowieniach.",
            lastFailure);
    }

    public DateOnly GetServiceDay()
        => MfApiServiceDay.FromUtc(_timeProvider.GetUtcNow(), _polandTimeZone);

    private bool IsLocallyBlocked(DateOnly serviceDay)
    {
        lock (_blockSync)
            return _localSearchAndCheckBlocks.Contains(serviceDay);
    }
}

public static class MfApiServiceDay
{
    private static readonly TimeZoneInfo PolandTimeZone = TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Warsaw", out var timeZone)
        ? timeZone
        : TimeZoneInfo.Local;

    public static DateOnly FromUtc(DateTimeOffset utcNow, TimeZoneInfo? timeZone = null)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, timeZone ?? PolandTimeZone).DateTime);
}
