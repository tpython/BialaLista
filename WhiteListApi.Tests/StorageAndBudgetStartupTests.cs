namespace WhiteListApi.Tests;

using Azure.Data.Tables;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WhiteListApi.Configuration;
using WhiteListApi.Services;

public sealed class StorageAndBudgetStartupTests
{
    [Fact]
    public void ProductionWithoutTableStorageUriUsesInMemoryBudgetAndQuotaStore()
    {
        string? previousEnv = Environment.GetEnvironmentVariable("TABLE_STORAGE_URI");
        Environment.SetEnvironmentVariable("TABLE_STORAGE_URI", null);
        try
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Production
            });

            string? tableUri = Program.ConfigureStorageAndBudget(builder, new MfApiProxyOptions(), blobServiceUri: null);

            Assert.Null(tableUri);
            using ServiceProvider provider = builder.Services.BuildServiceProvider();
            Assert.IsType<InMemoryMfApiRequestBudgetStore>(provider.GetRequiredService<IMfApiRequestBudgetStore>());
            Assert.IsType<InMemoryMfApiRequestBudgetStore>(provider.GetRequiredService<IClientQuotaStore>());
            Assert.Null(provider.GetService<TableClient>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("TABLE_STORAGE_URI", previousEnv);
        }
    }

    [Fact]
    public void ProductionWithTableStorageUriUsesAzureTableBudgetAndQuotaStore()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TABLE_STORAGE_URI"] = "https://example.table.core.windows.net/"
        });

        string? tableUri = Program.ConfigureStorageAndBudget(builder, new MfApiProxyOptions(), blobServiceUri: null);

        Assert.Equal("https://example.table.core.windows.net/", tableUri);
        using ServiceProvider provider = builder.Services.BuildServiceProvider();
        Assert.IsType<AzureTableMfApiRequestBudgetStore>(provider.GetRequiredService<IMfApiRequestBudgetStore>());
        Assert.IsType<AzureTableMfApiRequestBudgetStore>(provider.GetRequiredService<IClientQuotaStore>());
        Assert.NotNull(provider.GetService<TableClient>());
    }
}
