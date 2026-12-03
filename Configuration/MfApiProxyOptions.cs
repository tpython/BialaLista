namespace WhiteListApi.Configuration;

using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

public sealed class MfApiProxyOptions
{
    private static readonly Regex ValidTableName = new("^[A-Za-z][A-Za-z0-9]{2,62}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public string ApiBaseUrl { get; init; } = "https://wykazpodatnikowvat.mf.gov.pl/";
    public string FlatFileBaseUrl { get; init; } = "https://wykazpodatnikowvat.mf.gov.pl/plikplaski/";
    public int SearchDailyRequestLimit { get; init; } = 90;
    public int CheckDailyRequestLimit { get; init; } = 4_500;
    public int Wl2DailyRequestLimit { get; init; } = 45_000;
    public int RequestTimeoutSeconds { get; init; } = 15;
    public string QuotaTableName { get; init; } = "mfapiquota";
    public bool IncludeLocalCheckMetadata { get; init; } = true;
    public bool ConsoleRequestLogging { get; init; }
    public TimeSpan RequestTimeout => TimeSpan.FromSeconds(RequestTimeoutSeconds);

    public static MfApiProxyOptions Load(IConfiguration configuration)
    {
        string? searchLimit = configuration["MF_API_SEARCH_DAILY_REQUEST_LIMIT"]
            ?? configuration["MF_API_DAILY_REQUEST_LIMIT"];
        int searchDailyLimit = ParseLimit(searchLimit, "MF_API_SEARCH_DAILY_REQUEST_LIMIT", 90, 100);
        int checkDailyLimit = ParseLimit(configuration["MF_API_CHECK_DAILY_REQUEST_LIMIT"], "MF_API_CHECK_DAILY_REQUEST_LIMIT", 4_500, 5_000);
        int wl2DailyLimit = ParseLimit(configuration["MF_API_WL2_DAILY_REQUEST_LIMIT"], "MF_API_WL2_DAILY_REQUEST_LIMIT", 45_000, 50_000);
        int timeoutSeconds = ParseLimit(configuration["MF_API_REQUEST_TIMEOUT_SECONDS"], "MF_API_REQUEST_TIMEOUT_SECONDS", 15, 120);

        string tableName = configuration["MF_API_QUOTA_TABLE_NAME"] ?? "mfapiquota";
        if (!ValidTableName.IsMatch(tableName))
            throw new InvalidOperationException("MF_API_QUOTA_TABLE_NAME musi mieć 3–63 znaki, zaczynać się literą i zawierać wyłącznie litery oraz cyfry.");

        string apiBaseUrl = ParseBaseUrl(
            configuration["MF_API_BASE_URL"],
            "MF_API_BASE_URL",
            "https://wykazpodatnikowvat.mf.gov.pl/",
            rejectTrailingApiSegment: true);
        string flatFileBaseUrl = ParseBaseUrl(
            configuration["MF_FLAT_FILE_BASE_URL"],
            "MF_FLAT_FILE_BASE_URL",
            "https://wykazpodatnikowvat.mf.gov.pl/plikplaski/",
            rejectTrailingApiSegment: false);
        bool includeLocalCheckMetadata = ParseBool(
            configuration["CHECK_INCLUDE_LOCAL_METADATA"],
            "CHECK_INCLUDE_LOCAL_METADATA",
            defaultValue: true);
        bool consoleRequestLogging = ParseBool(
            configuration["CONSOLE_REQUEST_LOGGING"],
            "CONSOLE_REQUEST_LOGGING",
            defaultValue: false);

        return new MfApiProxyOptions
        {
            ApiBaseUrl = apiBaseUrl,
            FlatFileBaseUrl = flatFileBaseUrl,
            SearchDailyRequestLimit = searchDailyLimit,
            CheckDailyRequestLimit = checkDailyLimit,
            Wl2DailyRequestLimit = wl2DailyLimit,
            RequestTimeoutSeconds = timeoutSeconds,
            QuotaTableName = tableName,
            IncludeLocalCheckMetadata = includeLocalCheckMetadata,
            ConsoleRequestLogging = consoleRequestLogging
        };
    }

    private static string ParseBaseUrl(
        string? configuredValue,
        string key,
        string defaultValue,
        bool rejectTrailingApiSegment)
    {
        string raw = string.IsNullOrWhiteSpace(configuredValue) ? defaultValue : configuredValue.Trim();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException($"{key} musi być poprawnym adresem URL HTTP lub HTTPS.");
        }

        string trimmedPath = uri.AbsolutePath.TrimEnd('/');
        if (rejectTrailingApiSegment && trimmedPath.Equals("/api", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{key} musi wskazywać katalog główny hosta (bez '/api'), np. 'https://wykazpodatnikowvat.mf.gov.pl/'.");
        }

        string normalized = uri.ToString();
        return normalized.EndsWith('/') ? normalized : normalized + "/";
    }

    private static bool ParseBool(string? configuredValue, string key, bool defaultValue = false)
    {
        if (string.IsNullOrWhiteSpace(configuredValue))
            return defaultValue;

        if (bool.TryParse(configuredValue.Trim(), out bool parsed))
            return parsed;

        throw new InvalidOperationException($"{key} musi mieć wartość 'true' albo 'false'.");
    }

    private static int ParseLimit(string? configuredValue, string key, int defaultValue, int maxValue)
    {
        if (configuredValue is null)
            return defaultValue;

        if (!int.TryParse(configuredValue, NumberStyles.None, CultureInfo.InvariantCulture, out int limit)
            || limit is < 1 || limit > maxValue)
        {
            throw new InvalidOperationException($"{key} musi być liczbą z zakresu 1–{maxValue}.");
        }

        return limit;
    }
}
