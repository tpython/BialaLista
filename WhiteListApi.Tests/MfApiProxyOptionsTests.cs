namespace WhiteListApi.Tests;

using Microsoft.Extensions.Configuration;
using WhiteListApi.Configuration;
using Xunit;

public sealed class MfApiProxyOptionsTests
{
    [Fact]
    public void LoadUsesMigratedEndpointAndIndependentQuotaDefaults()
    {
        IConfiguration configuration = new ConfigurationBuilder().Build();

        MfApiProxyOptions options = MfApiProxyOptions.Load(configuration);

        Assert.Equal("https://wykazpodatnikowvat.mf.gov.pl/", options.ApiBaseUrl);
        Assert.Equal("https://wykazpodatnikowvat.mf.gov.pl/plikplaski/", options.FlatFileBaseUrl);
        Assert.Equal(90, options.SearchDailyRequestLimit);
        Assert.Equal(4_500, options.CheckDailyRequestLimit);
        Assert.Equal(45_000, options.Wl2DailyRequestLimit);
        Assert.Equal(15, options.RequestTimeoutSeconds);
        Assert.Equal("mfapiquota", options.QuotaTableName);
        Assert.True(options.IncludeLocalCheckMetadata);
        Assert.False(options.ConsoleRequestLogging);
    }

    [Theory]
    [InlineData("https://wykazpodatnikowvat.mf.gov.pl/api")]
    [InlineData("https://wykazpodatnikowvat.mf.gov.pl/api/")]
    [InlineData("not-a-url")]
    public void LoadRejectsInvalidApiBaseUrl(string url)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["MF_API_BASE_URL"] = url })
            .Build();

        Assert.Throws<InvalidOperationException>(() => MfApiProxyOptions.Load(configuration));
    }

    [Fact]
    public void LoadNormalizesTrailingSlashAndParsesCheckMetadataFlag()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MF_API_BASE_URL"] = "https://wykazpodatnikowvat.mf.gov.pl",
                ["MF_FLAT_FILE_BASE_URL"] = "https://wykazpodatnikowvat.mf.gov.pl/plikplaski",
                ["CHECK_INCLUDE_LOCAL_METADATA"] = "false",
                ["CONSOLE_REQUEST_LOGGING"] = "true"
            })
            .Build();

        MfApiProxyOptions options = MfApiProxyOptions.Load(configuration);

        Assert.Equal("https://wykazpodatnikowvat.mf.gov.pl/", options.ApiBaseUrl);
        Assert.Equal("https://wykazpodatnikowvat.mf.gov.pl/plikplaski/", options.FlatFileBaseUrl);
        Assert.False(options.IncludeLocalCheckMetadata);
        Assert.True(options.ConsoleRequestLogging);
    }

    [Fact]
    public void LoadRejectsInvalidConsoleRequestLoggingValue()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CONSOLE_REQUEST_LOGGING"] = "yes"
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => MfApiProxyOptions.Load(configuration));
    }

    [Fact]
    public void LegacyDailyLimitOverridesSearchLimitOnly()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MF_API_DAILY_REQUEST_LIMIT"] = "80"
            })
            .Build();

        MfApiProxyOptions options = MfApiProxyOptions.Load(configuration);

        Assert.Equal(80, options.SearchDailyRequestLimit);
        Assert.Equal(4_500, options.CheckDailyRequestLimit);
        Assert.Equal(45_000, options.Wl2DailyRequestLimit);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("101")]
    [InlineData("not-a-number")]
    public void LoadRejectsInvalidDailyLimit(string value)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MF_API_DAILY_REQUEST_LIMIT"] = value
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => MfApiProxyOptions.Load(configuration));
    }

    [Theory]
    [InlineData("MF_API_SEARCH_DAILY_REQUEST_LIMIT", "101")]
    [InlineData("MF_API_CHECK_DAILY_REQUEST_LIMIT", "5001")]
    [InlineData("MF_API_WL2_DAILY_REQUEST_LIMIT", "50001")]
    [InlineData("MF_API_REQUEST_TIMEOUT_SECONDS", "0")]
    [InlineData("MF_API_REQUEST_TIMEOUT_SECONDS", "121")]
    public void LoadRejectsLimitsAboveProviderCapsAndInvalidTimeout(string key, string value)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })
            .Build();

        Assert.Throws<InvalidOperationException>(() => MfApiProxyOptions.Load(configuration));
    }

    [Theory]
    [InlineData("mf_api_quota")]
    [InlineData("1table")]
    [InlineData("ab")]
    public void LoadRejectsInvalidAzureTableName(string tableName)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MF_API_QUOTA_TABLE_NAME"] = tableName
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => MfApiProxyOptions.Load(configuration));
    }
}
