namespace WhiteListApi.Services;

public interface IMfApiRequestBudget
{
    ValueTask<bool> TryAcquireAsync(MfApiRequestCategory category, CancellationToken ct);

    DateOnly GetServiceDay() => MfApiServiceDay.FromUtc(DateTimeOffset.UtcNow);

    ValueTask<bool> TryAcquireAsync(MfApiRequestCategory category, DateOnly serviceDay, CancellationToken ct)
        => TryAcquireAsync(category, ct);

    ValueTask MarkSearchAndCheckBlockedAsync(CancellationToken ct) => ValueTask.CompletedTask;

    ValueTask MarkSearchAndCheckBlockedAsync(DateOnly serviceDay, CancellationToken ct)
        => MarkSearchAndCheckBlockedAsync(ct);
}

public enum MfApiRequestCategory
{
    Search,
    Check,
    Wl2
}

public sealed class MfApiRequestBudgetUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);
