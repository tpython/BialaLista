namespace WhiteListApi.Configuration;

internal static class AzureTableNameValidator
{
    public static string GetValidated(string? configuredValue, string defaultValue, string settingName)
    {
        string tableName = configuredValue ?? defaultValue;
        if (tableName.Length is >= 3 and <= 63
            && char.IsAsciiLetter(tableName[0])
            && tableName.All(char.IsAsciiLetterOrDigit))
        {
            return tableName;
        }

        throw new InvalidOperationException(
            $"{settingName} musi zawierać 3-63 znaków alfanumerycznych i zaczynać się literą; otrzymano '{tableName}'.");
    }
}
