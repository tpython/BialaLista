namespace WhiteListApi.Services;

public interface IMfApiRequestBudgetStore
{
    ValueTask<bool> TryAcquireAsync(DateOnly day, MfApiRequestCategory category, int dailyLimit, CancellationToken ct);

    ValueTask BlockSearchAndCheckAsync(DateOnly day, CancellationToken ct) => ValueTask.CompletedTask;
}
