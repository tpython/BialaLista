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
        Assert.Equal(90, options.SearchDailyRequestLimit);
        Assert.Equal(4_500, options.CheckDailyRequestLimit);
        Assert.Equal(45_000, options.Wl2DailyRequestLimit);
        Assert.Equal(15, options.RequestTimeoutSeconds);
        Assert.Equal("mfapiquota", options.QuotaTableName);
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
