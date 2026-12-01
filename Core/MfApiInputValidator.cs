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
    private static readonly DateOnly RegisterEpochDate = new(2019, 9, 1);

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

        if (identifiers is null || identifiers.Count == 0
            || (!isBatch && identifiers.Count != 1))
            return Invalid(isBatch
                ? "Lista musi zawierać od 1 do 30 identyfikatorów."
                : "Metoda wymaga dokładnie jednego identyfikatora.");

        if (isBatch && identifiers.Count > MaxBatchSize)
            return new MfApiValidationError("WL-130", "Przekroczono maksymalną liczbę argumentów zapytania.");

        if (!isStatus && string.IsNullOrWhiteSpace(date))
            return new MfApiValidationError("WL-101", "Pole 'data' nie może być puste.");

        return null;
    }

    private static MfApiValidationError Invalid(string message)
        => new("MF-INVALID-INPUT", message);

    public static MfApiValidationError? ValidateCheck(
        string? identifier,
        string idType,
        string? bankAccount,
        string? date,
        DateOnly today)
    {
        bool isNip = idType.Equals("nip", StringComparison.OrdinalIgnoreCase);
        bool isRegon = idType.Equals("regon", StringComparison.OrdinalIgnoreCase);
        if (!isNip && !isRegon)
            return new MfApiValidationError("WL-190", "Niepoprawne żądanie.");

        if (string.IsNullOrWhiteSpace(identifier))
            return isNip
                ? new MfApiValidationError("WL-112", "Pole 'NIP' nie może być puste.")
                : new MfApiValidationError("WL-104", "Pole 'REGON' nie może być puste.");

        bool validIdentifierLength = isNip
            ? identifier.Length == 10
            : identifier.Length is 9 or 14;
        if (!validIdentifierLength)
            return isNip
                ? new MfApiValidationError("WL-113", "Pole 'NIP' ma nieprawidłową długość. Wymagane 10 znaków.")
                : new MfApiValidationError("WL-105", "Pole 'REGON' ma nieprawidłową długość. Wymagane 9 lub 14 znaków.");

        if (!ContainsOnlyAsciiDigits(identifier))
            return isNip
                ? new MfApiValidationError("WL-114", "Pole 'NIP' zawiera niedozwolone znaki. Wymagane tylko cyfry.")
                : new MfApiValidationError("WL-106", "Pole 'REGON' zawiera niedozwolone znaki. Wymagane tylko cyfry.");

        if (isNip ? !PolishIdentifiersValidator.IsValidNip(identifier) : !PolishIdentifiersValidator.IsValidRegon(identifier))
            return isNip
                ? new MfApiValidationError("WL-115", "Nieprawidłowy NIP.")
                : new MfApiValidationError("WL-107", "Nieprawidłowy REGON.");

        if (string.IsNullOrWhiteSpace(bankAccount))
            return new MfApiValidationError("WL-108", "Pole 'numer konta' nie może być puste.");
        if (bankAccount.Length != 26)
            return new MfApiValidationError("WL-109", "Pole 'numer konta' ma nieprawidłową długość. Wymagane 26 znaków.");
        if (!ContainsOnlyAsciiDigits(bankAccount))
            return new MfApiValidationError("WL-110", "Pole 'numer konta' zawiera niedozwolone znaki. Wymagane tylko cyfry.");
        if (!PolishIdentifiersValidator.IsValidNrb(bankAccount))
            return new MfApiValidationError("WL-111", "Nieprawidłowy numer konta bankowego.");

        if (string.IsNullOrWhiteSpace(date))
            return new MfApiValidationError("WL-101", "Pole 'data' nie może być puste.");
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsedDate))
            return new MfApiValidationError("WL-102", "Pole 'data' ma nieprawidłowy format.");
        if (parsedDate > today)
            return new MfApiValidationError("WL-103", "Data nie może być datą przyszłą.");
        if (parsedDate < RegisterEpochDate || parsedDate < today.AddYears(-5))
            return new MfApiValidationError("WL-118", "Data sprzed zakresu rejestru.");

        return null;
    }

    private static bool ContainsOnlyAsciiDigits(ReadOnlySpan<char> value)
    {
        foreach (char character in value)
        {
            if (character is < '0' or > '9')
                return false;
        }

        return true;
    }
}
