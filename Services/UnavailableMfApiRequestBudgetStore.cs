namespace WhiteListApi.Services;

public sealed class UnavailableMfApiRequestBudgetStore : IMfApiRequestBudgetStore
{
    public ValueTask<bool> TryAcquireAsync(DateOnly day, MfApiRequestCategory category, int dailyLimit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromException<bool>(new InvalidOperationException(
            "Brak skonfigurowanego współdzielonego magazynu limitu API MF."));
    }
}
