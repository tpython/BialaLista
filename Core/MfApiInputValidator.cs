namespace WhiteListApi.Core;

using System.Globalization;

public enum MfApiOperation
{
    SearchBankAccount,
    SearchBankAccounts,
    SearchNip,
    SearchNips,
    SearchRegon,
    SearchRegons,
    StatusByNip
}

public sealed record MfApiValidationError(string Code, string Message);

public static class MfApiInputValidator
{
    private const int MaxBatchSize = 30;

    public static MfApiValidationError? Validate(
        MfApiOperation operation,
        IReadOnlyList<string> identifiers,
        string? date)
    {
        bool isStatus = operation == MfApiOperation.StatusByNip;
        bool isBatch = operation is MfApiOperation.SearchBankAccounts or MfApiOperation.SearchNips or MfApiOperation.SearchRegons;
        if (!isStatus && operation is not (MfApiOperation.SearchBankAccount or MfApiOperation.SearchBankAccounts
            or MfApiOperation.SearchNip or MfApiOperation.SearchNips or MfApiOperation.SearchRegon or MfApiOperation.SearchRegons))
            return Invalid("Nieobsługiwana metoda API MF.");

        if (identifiers is null || identifiers.Count == 0 || (isBatch && identifiers.Count > MaxBatchSize)
            || (!isBatch && identifiers.Count != 1))
            return Invalid(isBatch
                ? "Lista musi zawierać od 1 do 30 identyfikatorów."
                : "Metoda wymaga dokładnie jednego identyfikatora.");

        if (!isStatus && !IsValidDate(date))
            return Invalid("Metoda search wymaga poprawnej daty w formacie YYYY-MM-DD.");
        if (isStatus && date is not null && !IsValidDate(date))
            return Invalid("Data musi mieć poprawny format YYYY-MM-DD.");

        foreach (string? identifier in identifiers)
        {
            bool valid = operation switch
            {
                MfApiOperation.SearchBankAccount or MfApiOperation.SearchBankAccounts
                    => identifier is not null && PolishIdentifiersValidator.IsValidNrb(identifier),
                MfApiOperation.SearchNip or MfApiOperation.SearchNips or MfApiOperation.StatusByNip
                    => identifier is not null && PolishIdentifiersValidator.IsValidNip(identifier),
                MfApiOperation.SearchRegon or MfApiOperation.SearchRegons
                    => identifier is not null && PolishIdentifiersValidator.IsValidRegon(identifier),
                _ => false
            };

            if (!valid)
                return Invalid("Co najmniej jeden identyfikator ma niepoprawny format lub sumę kontrolną.");
        }

        return null;
    }

    private static bool IsValidDate(string? value)
        => value is not null
            && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static MfApiValidationError Invalid(string message)
        => new("MF-INVALID-INPUT", message);
}
