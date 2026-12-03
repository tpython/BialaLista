namespace WhiteListApi.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using WhiteListApi.Endpoints;
using WhiteListApi.Services;

public sealed class VersionEndpointsTests
{
    [Theory]
    [InlineData("/version")]
    [InlineData("/version?apiKey=unknown-key")]
    [InlineData("/k/unknown-key/version")]
    public async Task VersionEndpointRejectsMissingOrUnknownClientKey(string path)
    {
        await using WebApplication app = await CreateAppAsync(dailyLimit: 10);
        HttpClient client = app.GetTestClient();

        using HttpResponseMessage response = await client.GetAsync(path);
        string body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(body);
        Assert.Equal("API-KEY-REQUIRED", doc.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("/version?apiKey=configured-key")]
    [InlineData("/k/configured-key/version")]
    public async Task VersionEndpointReturnsVersionForConfiguredClientKey(string path)
    {
        string expectedVersion = AppVersionProvider.GetVersion();
        await using WebApplication app = await CreateAppAsync(dailyLimit: 10, version: expectedVersion);
        HttpClient client = app.GetTestClient();

        using HttpResponseMessage response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument? doc = await response.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.NotNull(doc);
        Assert.Equal(expectedVersion, doc.RootElement.GetProperty("version").GetString());
    }

    [Fact]
    public async Task VersionEndpointEnforcesClientDailyQuota()
    {
        await using WebApplication app = await CreateAppAsync(dailyLimit: 1);
        HttpClient client = app.GetTestClient();

        using HttpResponseMessage first = await client.GetAsync("/k/configured-key/version");
        using HttpResponseMessage second = await client.GetAsync("/version?apiKey=configured-key");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
    }

    [Fact]
    public void AppVersionProviderReadsAndTrimsBaseDirectoryVersionFile()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"wl-version-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            File.WriteAllText(Path.Combine(tempRoot, AppVersionProvider.VersionFileName), "  2.4.1 \n");

            string version = AppVersionProvider.GetVersion(baseDirectory: tempRoot);

            Assert.Equal("2.4.1", version);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void AppVersionProviderFallsBackToContentRootAndAssemblyVersion()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"wl-version-{Guid.NewGuid():N}");
        string baseDir = Path.Combine(tempRoot, "base");
        string contentRoot = Path.Combine(tempRoot, "content");
        Directory.CreateDirectory(baseDir);
        Directory.CreateDirectory(contentRoot);
        try
        {
            File.WriteAllText(Path.Combine(contentRoot, AppVersionProvider.VersionFileName), "3.1.0\r\n");
            Assert.Equal("3.1.0", AppVersionProvider.GetVersion(contentRootPath: contentRoot, baseDirectory: baseDir));

            File.WriteAllText(Path.Combine(contentRoot, AppVersionProvider.VersionFileName), "   \n");
            string fallback = AppVersionProvider.GetVersion(contentRootPath: contentRoot, baseDirectory: baseDir);
            Assert.False(string.IsNullOrWhiteSpace(fallback));
            Assert.DoesNotContain('+', fallback);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void OutputDirectoryIncludesRepoVersionFileAndMatchesAssemblyVersion()
    {
        string outputVersionPath = Path.Combine(AppContext.BaseDirectory, AppVersionProvider.VersionFileName);
        Assert.True(File.Exists(outputVersionPath));
        string expected = File.ReadAllText(outputVersionPath).Trim();
        Assert.False(string.IsNullOrWhiteSpace(expected));
        Assert.Equal(expected, AppVersionProvider.GetVersion());
        Assert.Equal(expected, AppVersionProvider.GetAssemblyVersion(typeof(Program).Assembly));
    }

    private static async Task<WebApplication> CreateAppAsync(int dailyLimit, string version = "1.0.0")
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing"
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IClientQuotaStore>(new InMemoryMfApiRequestBudgetStore());
        builder.Services.AddSingleton<IReadOnlyDictionary<string, int>>(
            new Dictionary<string, int>(StringComparer.Ordinal) { ["configured-key"] = dailyLimit });
        builder.Services.AddSingleton(TimeProvider.System);

        WebApplication app = builder.Build();
        app.UseRouting();
        app.UseMiddleware<ClientQuotaMiddleware>();
        app.MapVersionEndpoints(version);
        await app.StartAsync();
        return app;
    }
}
