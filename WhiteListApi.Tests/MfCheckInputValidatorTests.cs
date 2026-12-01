namespace WhiteListApi.Tests;

using WhiteListApi.Core;
using Xunit;

public sealed class MfCheckInputValidatorTests
{
    private const string ValidNip = "5260250995";
    private const string ValidRegon = "012584144";
    private const string ValidNrb = "94102010260000140201648043";
    private static readonly DateOnly Today = new(2026, 12, 1);

    [Theory]
    [InlineData("nip", null, "94102010260000140201648043", "2026-11-30", "WL-112")]
    [InlineData("nip", "526025099", "94102010260000140201648043", "2026-11-30", "WL-113")]
    [InlineData("nip", "52602509x5", "94102010260000140201648043", "2026-11-30", "WL-114")]
    [InlineData("nip", "5260250994", "94102010260000140201648043", "2026-11-30", "WL-115")]
    [InlineData("regon", null, "94102010260000140201648043", "2026-11-30", "WL-104")]
    [InlineData("regon", "01258414", "94102010260000140201648043", "2026-11-30", "WL-105")]
    [InlineData("regon", "01258414x", "94102010260000140201648043", "2026-11-30", "WL-106")]
    [InlineData("regon", "012584145", "94102010260000140201648043", "2026-11-30", "WL-107")]
    [InlineData("nip", "5260250995", null, "2026-11-30", "WL-108")]
    [InlineData("nip", "5260250995", "9410201026000014020164804", "2026-11-30", "WL-109")]
    [InlineData("nip", "5260250995", "9410201026000014020164804x", "2026-11-30", "WL-110")]
    [InlineData("nip", "5260250995", "94102010260000140201648042", "2026-11-30", "WL-111")]
    [InlineData("nip", "5260250995", "94102010260000140201648043", null, "WL-101")]
    [InlineData("nip", "5260250995", "94102010260000140201648043", "30-11-2026", "WL-102")]
    [InlineData("nip", "5260250995", "94102010260000140201648043", "2026-12-02", "WL-103")]
    [InlineData("nip", "5260250995", "94102010260000140201648043", "2021-11-30", "WL-118")]
    [InlineData("nip", "5260250995", "94102010260000140201648043", "2019-08-31", "WL-118")]
    public void ValidateCheck_ReturnsTheDocumentedMfCode(
        string idType,
        string? identifier,
        string? bankAccount,
        string? date,
        string expectedCode)
    {
        MfApiValidationError? error = MfApiInputValidator.ValidateCheck(
            identifier, idType, bankAccount, date, Today);

        Assert.Equal(expectedCode, error?.Code);
    }

    [Theory]
    [InlineData("nip", ValidNip, "2026-11-30")]
    [InlineData("regon", ValidRegon, "2026-11-30")]
    [InlineData("nip", ValidNip, "2021-12-01")]
    public void ValidateCheck_AcceptsValidInput(string idType, string identifier, string date)
    {
        Assert.Null(MfApiInputValidator.ValidateCheck(
            identifier, idType, ValidNrb, date, Today));
    }
}
