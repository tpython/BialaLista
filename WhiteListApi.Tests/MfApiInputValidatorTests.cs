namespace WhiteListApi.Tests;

using WhiteListApi.Core;

public sealed class MfApiInputValidatorTests
{
    [Theory]
    [InlineData(MfApiOperation.SearchBankAccount, "94102010260000140201648043")]
    [InlineData(MfApiOperation.SearchNip, "5260250995")]
    [InlineData(MfApiOperation.SearchRegon, "012584144")]
    [InlineData(MfApiOperation.SearchRegon, "01258414400010")]
    [InlineData(MfApiOperation.StatusByNip, "5260250995")]
    public void Validate_AcceptsValidSingleIdentifier(MfApiOperation operation, string identifier)
    {
        string? date = operation == MfApiOperation.StatusByNip ? null : "2026-11-30";

        Assert.Null(MfApiInputValidator.Validate(operation, [identifier], date));
    }

    [Theory]
    [InlineData(MfApiOperation.SearchBankAccount)]
    [InlineData(MfApiOperation.SearchBankAccounts)]
    [InlineData(MfApiOperation.SearchNip)]
    [InlineData(MfApiOperation.SearchNips)]
    [InlineData(MfApiOperation.SearchRegon)]
    [InlineData(MfApiOperation.SearchRegons)]
    public void Validate_RequiresNonEmptyDateForSearch_AndLeavesFormatValidationToMf(MfApiOperation operation)
    {
        Assert.Equal("WL-101", MfApiInputValidator.Validate(operation, ["5260250995"], null)?.Code);
        Assert.Equal("WL-101", MfApiInputValidator.Validate(operation, ["5260250995"], "   ")?.Code);
        Assert.Null(MfApiInputValidator.Validate(operation, ["5260250995"], "2026-02-30"));
        Assert.Null(MfApiInputValidator.Validate(operation, ["5260250995"], "30-11-2026"));
    }

    [Theory]
    [InlineData("2026-11-30")]
    [InlineData(null)]
    public void Validate_StatusLeavesProvidedDateValidationToMf(string? date)
    {
        Assert.Null(MfApiInputValidator.Validate(MfApiOperation.StatusByNip, ["5260250995"], date));
    }

    [Fact]
    public void Validate_StatusForwardsInvalidNipToMf()
    {
        Assert.Null(MfApiInputValidator.Validate(MfApiOperation.StatusByNip, ["bad-nip"], "not-a-date"));
    }

    [Theory]
    [InlineData(MfApiOperation.SearchBankAccounts, "94102010260000140201648043", "bad-account")]
    [InlineData(MfApiOperation.SearchNips, "5260250995", "5260250994")]
    [InlineData(MfApiOperation.SearchRegons, "012584144", "012584145")]
    public void Validate_LeavesMalformedListItemsToMf(MfApiOperation operation, string valid, string invalid)
    {
        Assert.Null(MfApiInputValidator.Validate(operation, [valid, invalid], "2026-11-30"));
    }

    [Theory]
    [InlineData(MfApiOperation.SearchBankAccounts, "94102010260000140201648043")]
    [InlineData(MfApiOperation.SearchNips, "5260250995")]
    [InlineData(MfApiOperation.SearchRegons, "012584144")]
    public void Validate_AcceptsListsFromOneThroughThirty(MfApiOperation operation, string identifier)
    {
        Assert.Null(MfApiInputValidator.Validate(operation, [identifier], "2026-11-30"));
        Assert.Null(MfApiInputValidator.Validate(operation, Enumerable.Repeat(identifier, 30).ToArray(), "2026-11-30"));
        MfApiValidationError? error = MfApiInputValidator.Validate(operation, Enumerable.Repeat(identifier, 31).ToArray(), "2026-11-30");
        Assert.Equal("WL-130", error?.Code);
    }

    [Theory]
    [InlineData(MfApiOperation.SearchBankAccounts)]
    [InlineData(MfApiOperation.SearchNips)]
    [InlineData(MfApiOperation.SearchRegons)]
    public void Validate_RejectsEmptyListsButForwardsEmptyElementsToMf(MfApiOperation operation)
    {
        Assert.NotNull(MfApiInputValidator.Validate(operation, [], "2026-11-30"));
        Assert.Null(MfApiInputValidator.Validate(operation, [""], "2026-11-30"));
        Assert.Null(MfApiInputValidator.Validate(operation, ["5260250995", ""], "2026-11-30"));
    }
}
