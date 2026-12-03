namespace WhiteListApi.Tests;

using System.Runtime.InteropServices;
using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using WhiteListApi.Core;
using WhiteListApi.Services;
using WhiteListApi.Storage;
using Xunit;

public class MultiDayWhiteListManagerTests
{
    private class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new HttpClient();
    }

    [Fact]
    public async Task CheckAccountAsync_ReturnsTak_WhenAccountInLocalBin()
    {
        string dateIso = "2026-10-14";
        string rawDate = "20261014";
        string nip = "5260250995";
        string account = "94102010260000140201648043";

        Span<byte> fullHash = stackalloc byte[64];
        WhiteListHasher.ComputeFullHash(rawDate, nip, account, fullHash, iterations: 10);
        UInt128 hash = BinaryPrimitives.ReadUInt128BigEndian(fullHash[..16]);

        string tempBin = Path.GetTempFileName();
        string suffixPath = tempBin + ".suffix.bin";
        string orderPath = tempBin + ".order.bin";
        try
        {
            byte[] bytes = new byte[16];
            MemoryMarshal.Write(bytes, in hash);
            File.WriteAllBytes(tempBin, bytes);
            File.WriteAllBytes(suffixPath, fullHash[16..].ToArray());
            byte[] orderBytes = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(orderBytes, int.MinValue);
            File.WriteAllBytes(orderPath, orderBytes);

            var cache = new MemoryCache(new MemoryCacheOptions());
            var auditService = new AuditLogChannelService(new EmptyServiceProvider(), NullLogger<AuditLogChannelService>.Instance);
            var budget = new StubMfApiRequestBudget(true);
            using var manager = new MultiDayWhiteListManager(
                new DummyHttpClientFactory(),
                cache,
                auditService,
                NullLogger<MultiDayWhiteListManager>.Instance,
                budget);

            manager.RegisterOrUpdateDay(dateIso, tempBin, 10, [], expectedHashCount: 1);

            Assert.True(manager.HasDayLoaded(rawDate));
            Assert.Contains(rawDate, manager.GetLoadedDates());

            var result = await manager.CheckAccountAsync(nip, account, dateIso, "nip", CancellationToken.None);

            var okResult = Assert.IsAssignableFrom<IValueHttpResult>(result);
            Assert.NotNull(okResult.Value);

            JsonElement localJson = JsonSerializer.SerializeToElement(okResult.Value);
            Assert.Equal("TAK", localJson.GetProperty("result").GetProperty("accountAssigned").GetString());
            string requestId = localJson.GetProperty("result").GetProperty("requestId").GetString()!;
            string requestDateTime = localJson.GetProperty("result").GetProperty("requestDateTime").GetString()!;
            Assert.Equal("Czynny", localJson.GetProperty("result").GetProperty("statusVat").GetString());
            Assert.StartsWith("L", requestId, StringComparison.Ordinal);
            Assert.True(requestId.Length <= 18);
            Assert.Equal(19, requestDateTime.Length);
            Assert.Equal(0, budget.CallCount);
        }
        finally
        {
            if (File.Exists(tempBin)) File.Delete(tempBin);
            if (File.Exists(suffixPath)) File.Delete(suffixPath);
            if (File.Exists(orderPath)) File.Delete(orderPath);
        }
    }

    [Fact]
    public void EnforceRetentionPolicy_RemovesDatesOlderThanThreeDays()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var auditService = new AuditLogChannelService(new EmptyServiceProvider(), NullLogger<AuditLogChannelService>.Instance);
        using var manager = new MultiDayWhiteListManager(
            new DummyHttpClientFactory(),
            cache,
            auditService,
            NullLogger<MultiDayWhiteListManager>.Instance,
            new StubMfApiRequestBudget(true));

        DateTime today = new DateTime(2026, 10, 14);

        string tempBinToday = CreateDummyBin();
        string tempBinYesterday = CreateDummyBin();
        string tempBinTwoDaysAgo = CreateDummyBin();
        string tempBinFourDaysAgo = CreateDummyBin();

        try
        {
            manager.RegisterOrUpdateDay("2026-10-14", tempBinToday, 5000, []);
            manager.RegisterOrUpdateDay("2026-10-13", tempBinYesterday, 5000, []);
            manager.RegisterOrUpdateDay("2026-10-12", tempBinTwoDaysAgo, 5000, []);
            manager.RegisterOrUpdateDay("2026-10-10", tempBinFourDaysAgo, 5000, []);

            Assert.True(manager.HasDayLoaded("20261014"));
            Assert.True(manager.HasDayLoaded("20261013"));
            Assert.True(manager.HasDayLoaded("20261012"));
            Assert.True(manager.HasDayLoaded("20261010"));

            manager.EnforceRetentionPolicy(today);

            Assert.True(manager.HasDayLoaded("20261014"));
            Assert.True(manager.HasDayLoaded("20261013"));
            Assert.True(manager.HasDayLoaded("20261012"));
            Assert.False(manager.HasDayLoaded("20261010"));
        }
        finally
        {
            if (File.Exists(tempBinToday)) File.Delete(tempBinToday);
            if (File.Exists(tempBinYesterday)) File.Delete(tempBinYesterday);
            if (File.Exists(tempBinTwoDaysAgo)) File.Delete(tempBinTwoDaysAgo);
            if (File.Exists(tempBinFourDaysAgo)) File.Delete(tempBinFourDaysAgo);
        }
    }

    [Fact]
    public void DaySnapshot_Dispose_DoesNotDeleteBinaryFile()
    {
        string dummyBin = CreateDummyBin();
        try
        {
            var store = new WhiteListBinaryStore(dummyBin, 10);
            var matcher = new VirtualAccountMaskMatcher([]);
            var snapshot = new DaySnapshot("20261014", store, matcher, dummyBin);

            snapshot.Dispose();

            // Plik musi nadal istnieć na dysku po Dispose()
            Assert.True(File.Exists(dummyBin));
        }
        finally
        {
            if (File.Exists(dummyBin)) File.Delete(dummyBin);
        }
    }

    [Fact]
    public void EnforceRetentionPolicy_DeletesExpiredBinaryFileFromDisk()
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        var auditService = new AuditLogChannelService(new EmptyServiceProvider(), NullLogger<AuditLogChannelService>.Instance);
        using var manager = new MultiDayWhiteListManager(
            new DummyHttpClientFactory(),
            cache,
            auditService,
            NullLogger<MultiDayWhiteListManager>.Instance,
            new StubMfApiRequestBudget(true));

        DateTime today = new DateTime(2026, 10, 14);
        string tempBinFourDaysAgo = CreateDummyBin();

        try
        {
            manager.RegisterOrUpdateDay("2026-10-10", tempBinFourDaysAgo, 5000, []);
            Assert.True(File.Exists(tempBinFourDaysAgo));

            manager.EnforceRetentionPolicy(today);

            // Po EnforceRetentionPolicy plik przeterminowany powinien zostać skasowany z dysku
            Assert.False(File.Exists(tempBinFourDaysAgo));
        }
        finally
        {
            if (File.Exists(tempBinFourDaysAgo)) File.Delete(tempBinFourDaysAgo);
        }
    }

    [Fact]
    public async Task CheckAccountAsync_FallsBackToMfApi_WhenNotLoaded_AndLogsAudit()
    {
        string mfJson = """
        {
            "result": {
                "requestId": "20261014-mf-test-123",
                "accountAssigned": "TAK",
                "requestDateTime": "14-10-2026 18:00:00"
            }
        }
        """;

        var fakeHandler = new FakeHttpMessageHandler(mfJson, System.Net.HttpStatusCode.OK);
        var clientFactory = new MockHttpClientFactory(new HttpClient(fakeHandler) { BaseAddress = new Uri("https://mock.mf.gov.pl/") });
        var cache = new MemoryCache(new MemoryCacheOptions());
        var auditService = new AuditLogChannelService(new EmptyServiceProvider(), NullLogger<AuditLogChannelService>.Instance);
        var budget = new StubMfApiRequestBudget(true);
        using var manager = new MultiDayWhiteListManager(
            clientFactory,
            cache,
            auditService,
            NullLogger<MultiDayWhiteListManager>.Instance,
            budget);

        // 1. Pierwsze zapytanie - wywołanie MF i zapis do cache
        var result1 = await manager.CheckAccountAsync("5260250995", "94102010260000140201648043", "2026-10-14", "nip", CancellationToken.None);
        var contentResult1 = Assert.IsAssignableFrom<IContentTypeHttpResult>(result1);
        Assert.Equal(200, (result1 as IStatusCodeHttpResult)?.StatusCode);
        Assert.DoesNotContain("statusVat", ((Microsoft.AspNetCore.Http.HttpResults.ContentHttpResult)result1).ResponseContent ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(1, fakeHandler.CallCount);
        Assert.Equal(1, budget.CallCount);
        Assert.Equal(MfApiRequestCategory.Check, budget.LastCategory);

        // 2. Drugie zapytanie - powinno trafić w cache (CallCount nadal 1), ale również przejść poprawnie
        var result2 = await manager.CheckAccountAsync("5260250995", "94102010260000140201648043", "2026-10-14", "nip", CancellationToken.None);
        Assert.Equal(200, (result2 as IStatusCodeHttpResult)?.StatusCode);
        var cachedValue = Assert.IsAssignableFrom<IValueHttpResult>(result2);
        JsonElement cachedJson = JsonSerializer.SerializeToElement(cachedValue.Value);
        Assert.Equal("20261014-mf-test-123", cachedJson.GetProperty("result").GetProperty("requestId").GetString());
        Assert.Equal("14-10-2026 18:00:00", cachedJson.GetProperty("result").GetProperty("requestDateTime").GetString());
        Assert.False(cachedJson.GetProperty("result").TryGetProperty("statusVat", out _));
        Assert.Equal(1, fakeHandler.CallCount);
        Assert.Equal(1, budget.CallCount);
        Assert.Equal(MfApiRequestCategory.Check, budget.LastCategory);
    }

    [Fact]
    public async Task CheckAccountAsync_DirectlyFallsBackToMfApi_ForRegon_EvenWhenLocalDayIsLoaded()
    {
        string mfJson = """
        {
            "result": {
                "requestId": "20261014-mf-regon-test",
                "accountAssigned": "TAK",
                "requestDateTime": "14-10-2026 19:00:00"
            }
        }
        """;

        var fakeHandler = new FakeHttpMessageHandler(mfJson, System.Net.HttpStatusCode.OK);
        var clientFactory = new MockHttpClientFactory(new HttpClient(fakeHandler) { BaseAddress = new Uri("https://mock.mf.gov.pl/") });
        var cache = new MemoryCache(new MemoryCacheOptions());
        var auditService = new AuditLogChannelService(new EmptyServiceProvider(), NullLogger<AuditLogChannelService>.Instance);
        var budget = new StubMfApiRequestBudget(true);
        using var manager = new MultiDayWhiteListManager(
            clientFactory,
            cache,
            auditService,
            NullLogger<MultiDayWhiteListManager>.Instance,
            budget);

        string dummyBin = CreateDummyBin();
        try
        {
            // Rejestrujemy dzień lokalny (który zawiera wyłącznie NIP-y)
            manager.RegisterOrUpdateDay("2026-10-14", dummyBin, 5000, []);
            Assert.True(manager.HasDayLoaded("20261014"));

            // Sprawdzamy REGON - nie powinien szukać w pliku płaskim NIP-ów, lecz uderzyć prosto do MF API
            var result = await manager.CheckAccountAsync("012584144", "94102010260000140201648043", "2026-10-14", "regon", CancellationToken.None);

            Assert.Equal(200, (result as IStatusCodeHttpResult)?.StatusCode);
            Assert.Equal(1, fakeHandler.CallCount);
            Assert.Equal(1, budget.CallCount);
        }
        finally
        {
            if (File.Exists(dummyBin)) File.Delete(dummyBin);
        }
    }

    private static string CreateDummyBin()
    {
        string p = Path.GetTempFileName();
        byte[] bytes = new byte[16];
        File.WriteAllBytes(p, bytes);
        return p;
    }

    private class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private class MockHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    [Fact]
    public async Task CheckAccountAsync_Returns429WithoutMfCall_WhenBudgetIsExhausted()
    {
        var fakeHandler = new FakeHttpMessageHandler("{}", System.Net.HttpStatusCode.OK);
        var clientFactory = new MockHttpClientFactory(new HttpClient(fakeHandler) { BaseAddress = new Uri("https://mock.mf.gov.pl/") });
        var cache = new MemoryCache(new MemoryCacheOptions());
        var auditService = new AuditLogChannelService(new EmptyServiceProvider(), NullLogger<AuditLogChannelService>.Instance);
        var budget = new StubMfApiRequestBudget(false);
        using var manager = new MultiDayWhiteListManager(
            clientFactory,
            cache,
            auditService,
            NullLogger<MultiDayWhiteListManager>.Instance,
            budget);

        var result = await manager.CheckAccountAsync("5260250995", "94102010260000140201648043", "2026-10-14", "nip", CancellationToken.None);

        Assert.Equal(StatusCodes.Status429TooManyRequests, (result as IStatusCodeHttpResult)?.StatusCode);
        Assert.Equal(1, budget.CallCount);
        Assert.Equal(0, fakeHandler.CallCount);
    }

    [Fact]
    public async Task CheckAccountAsync_Returns503WithoutMfCall_WhenBudgetStoreIsUnavailable()
    {
        var fakeHandler = new FakeHttpMessageHandler("{}", System.Net.HttpStatusCode.OK);
        var clientFactory = new MockHttpClientFactory(new HttpClient(fakeHandler) { BaseAddress = new Uri("https://mock.mf.gov.pl/") });
        var cache = new MemoryCache(new MemoryCacheOptions());
        var auditService = new AuditLogChannelService(new EmptyServiceProvider(), NullLogger<AuditLogChannelService>.Instance);
        using var manager = new MultiDayWhiteListManager(
            clientFactory,
            cache,
            auditService,
            NullLogger<MultiDayWhiteListManager>.Instance,
            new ThrowingMfApiRequestBudget());

        var result = await manager.CheckAccountAsync("5260250995", "94102010260000140201648043", "2026-10-14", "nip", CancellationToken.None);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, (result as IStatusCodeHttpResult)?.StatusCode);
        Assert.Equal(0, fakeHandler.CallCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckAccountAsync_ControlsSyntheticMetadata_BasedOnOption(bool includeLocalMetadata)
    {
        string dateIso = "2026-10-14";
        string rawDate = "20261014";
        string nip = "5260250995";
        string account = "94102010260000140201648043";

        Span<byte> fullHash = stackalloc byte[64];
        WhiteListHasher.ComputeFullHash(rawDate, nip, account, fullHash, iterations: 10);
        UInt128 hash = BinaryPrimitives.ReadUInt128BigEndian(fullHash[..16]);

        string tempBin = Path.GetTempFileName();
        string suffixPath = tempBin + ".suffix.bin";
        string orderPath = tempBin + ".order.bin";
        try
        {
            byte[] bytes = new byte[16];
            MemoryMarshal.Write(bytes, in hash);
            File.WriteAllBytes(tempBin, bytes);
            File.WriteAllBytes(suffixPath, fullHash[16..].ToArray());
            byte[] orderBytes = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(orderBytes, int.MinValue);
            File.WriteAllBytes(orderPath, orderBytes);

            var cache = new MemoryCache(new MemoryCacheOptions());
            var auditService = new AuditLogChannelService(new EmptyServiceProvider(), NullLogger<AuditLogChannelService>.Instance);
            var options = new WhiteListApi.Configuration.MfApiProxyOptions { IncludeLocalCheckMetadata = includeLocalMetadata };
            using var manager = new MultiDayWhiteListManager(
                new DummyHttpClientFactory(),
                cache,
                auditService,
                NullLogger<MultiDayWhiteListManager>.Instance,
                new StubMfApiRequestBudget(true),
                options);

            manager.RegisterOrUpdateDay(dateIso, tempBin, 10, [], expectedHashCount: 1);

            var result = await manager.CheckAccountAsync(nip, account, dateIso, "nip", CancellationToken.None);
            var okResult = Assert.IsAssignableFrom<IValueHttpResult>(result);
            JsonElement json = JsonSerializer.SerializeToElement(okResult.Value);
            JsonElement resultJson = json.GetProperty("result");
            Assert.Equal("TAK", resultJson.GetProperty("accountAssigned").GetString());

            if (includeLocalMetadata)
            {
                string requestId = resultJson.GetProperty("requestId").GetString()!;
                string requestDateTime = resultJson.GetProperty("requestDateTime").GetString()!;

                Assert.StartsWith("L", requestId, StringComparison.Ordinal);
                Assert.True(requestId.Length <= 18);
                Assert.Equal(19, requestDateTime.Length);
            }
            else
            {
                Assert.False(resultJson.TryGetProperty("requestId", out _));
                Assert.False(resultJson.TryGetProperty("requestDateTime", out _));
            }
        }
        finally
        {
            if (File.Exists(tempBin)) File.Delete(tempBin);
            if (File.Exists(suffixPath)) File.Delete(suffixPath);
            if (File.Exists(orderPath)) File.Delete(orderPath);
        }
    }

    [Theory]
    [InlineData("active-account", false, "TAK", "Czynny", null)]
    [InlineData("active-account", true, "TAK", "Czynny", "ACCOUNT")]
    [InlineData("exempt-account", false, "TAK", "Zwolniony", null)]
    [InlineData("exempt-account", true, "TAK", "Zwolniony", "ACCOUNT")]
    [InlineData("none", false, "NIE", null, null)]
    [InlineData("active-nip-only", true, "NIE", "Czynny", "NIP_ONLY")]
    [InlineData("exempt-nip-only", true, "NIE", "Zwolniony", "NIP_ONLY")]
    [InlineData("none", true, "NIE", null, "NONE")]
    public async Task CheckAccountAsync_ReturnsStatusVatOnlyWhenKnown_FromLocalSnapshot(
        string scenario,
        bool fallbackToNipOnly,
        string expectedAssigned,
        string? expectedStatusVat,
        string? expectedLookupMatch)
    {
        string dateIso = "2026-10-14";
        string rawDate = "20261014";
        string nip = "5260250995";
        string account = "94102010260000140201648043";
        string otherAccount = "61109010140000071219812874";

        Span<byte> fullHash = stackalloc byte[64];
        bool isActive;
        switch (scenario)
        {
            case "active-account":
                WhiteListHasher.ComputeFullHash(rawDate, nip, account, fullHash, iterations: 10);
                isActive = true;
                break;
            case "exempt-account":
                WhiteListHasher.ComputeFullHash(rawDate, nip, account, fullHash, iterations: 10);
                isActive = false;
                break;
            case "active-nip-only":
                WhiteListHasher.ComputeFullHash(rawDate, nip, ReadOnlySpan<char>.Empty, fullHash, iterations: 10);
                isActive = true;
                break;
            case "exempt-nip-only":
                WhiteListHasher.ComputeFullHash(rawDate, nip, ReadOnlySpan<char>.Empty, fullHash, iterations: 10);
                isActive = false;
                break;
            default:
                WhiteListHasher.ComputeFullHash(rawDate, nip, otherAccount, fullHash, iterations: 10);
                isActive = true;
                break;
        }

        UInt128 prefix = BinaryPrimitives.ReadUInt128BigEndian(fullHash[..16]);
        string tempBin = Path.GetTempFileName();
        string suffixPath = tempBin + ".suffix.bin";
        string orderPath = tempBin + ".order.bin";
        try
        {
            byte[] bytes = new byte[16];
            MemoryMarshal.Write(bytes, in prefix);
            File.WriteAllBytes(tempBin, bytes);
            File.WriteAllBytes(suffixPath, fullHash[16..].ToArray());
            byte[] orderBytes = new byte[sizeof(int)];
            int encodedIndex = isActive ? int.MinValue : 0;
            BinaryPrimitives.WriteInt32LittleEndian(orderBytes, encodedIndex);
            File.WriteAllBytes(orderPath, orderBytes);

            var cache = new MemoryCache(new MemoryCacheOptions());
            var auditService = new AuditLogChannelService(new EmptyServiceProvider(), NullLogger<AuditLogChannelService>.Instance);
            using var manager = new MultiDayWhiteListManager(
                new DummyHttpClientFactory(),
                cache,
                auditService,
                NullLogger<MultiDayWhiteListManager>.Instance,
                new StubMfApiRequestBudget(true));

            manager.RegisterOrUpdateDay(dateIso, tempBin, 10, [], expectedHashCount: 1);

            IResult result = await manager.CheckAccountAsync(
                nip, account, dateIso, "nip", CancellationToken.None, fallbackToNipOnly);
            var okResult = Assert.IsAssignableFrom<IValueHttpResult>(result);
            JsonElement resultJson = JsonSerializer.SerializeToElement(okResult.Value).GetProperty("result");

            Assert.Equal(expectedAssigned, resultJson.GetProperty("accountAssigned").GetString());
            if (expectedStatusVat is null)
            {
                Assert.False(resultJson.TryGetProperty("statusVat", out _));
            }
            else
            {
                Assert.Equal(expectedStatusVat, resultJson.GetProperty("statusVat").GetString());
            }

            if (expectedLookupMatch is null)
            {
                Assert.False(resultJson.TryGetProperty("lookupMatch", out _));
            }
            else
            {
                Assert.Equal(expectedLookupMatch, resultJson.GetProperty("lookupMatch").GetString());
            }
        }
        finally
        {
            if (File.Exists(tempBin)) File.Delete(tempBin);
            if (File.Exists(suffixPath)) File.Delete(suffixPath);
            if (File.Exists(orderPath)) File.Delete(orderPath);
        }
    }

    [Fact]
    public async Task CheckAccountAsync_ReturnsTakAndStatusVatZwolniony_WhenMatchedByExemptMask()
    {
        string dateIso = "2026-10-14";
        string rawDate = "20261014";
        string nip = "5260250995";
        string realAccount = "94102010260000140201648043";
        string mask = "9410201026YYYYYYXXXXXXXXXX";

        Span<char> maskedAccount = stackalloc char[26];
        Assert.True(VirtualAccountMaskMatcher.TryApplyMask(realAccount, mask, maskedAccount));

        Span<byte> fullHash = stackalloc byte[64];
        WhiteListHasher.ComputeFullHash(rawDate, nip, maskedAccount, fullHash, iterations: 10);
        UInt128 prefix = BinaryPrimitives.ReadUInt128BigEndian(fullHash[..16]);

        string tempBin = Path.GetTempFileName();
        string suffixPath = tempBin + ".suffix.bin";
        string orderPath = tempBin + ".order.bin";
        try
        {
            byte[] bytes = new byte[16];
            MemoryMarshal.Write(bytes, in prefix);
            File.WriteAllBytes(tempBin, bytes);
            File.WriteAllBytes(suffixPath, fullHash[16..].ToArray());
            byte[] orderBytes = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(orderBytes, 0);
            File.WriteAllBytes(orderPath, orderBytes);

            var cache = new MemoryCache(new MemoryCacheOptions());
            var auditService = new AuditLogChannelService(new EmptyServiceProvider(), NullLogger<AuditLogChannelService>.Instance);
            using var manager = new MultiDayWhiteListManager(
                new DummyHttpClientFactory(),
                cache,
                auditService,
                NullLogger<MultiDayWhiteListManager>.Instance,
                new StubMfApiRequestBudget(true));

            manager.RegisterOrUpdateDay(dateIso, tempBin, 10, [mask], expectedHashCount: 1);

            IResult result = await manager.CheckAccountAsync(
                nip, realAccount, dateIso, "nip", CancellationToken.None, fallbackToNipOnly: true);
            var okResult = Assert.IsAssignableFrom<IValueHttpResult>(result);
            JsonElement resultJson = JsonSerializer.SerializeToElement(okResult.Value).GetProperty("result");

            Assert.Equal("TAK", resultJson.GetProperty("accountAssigned").GetString());
            Assert.Equal("Zwolniony", resultJson.GetProperty("statusVat").GetString());
            Assert.Equal("ACCOUNT", resultJson.GetProperty("lookupMatch").GetString());
        }
        finally
        {
            if (File.Exists(tempBin)) File.Delete(tempBin);
            if (File.Exists(suffixPath)) File.Delete(suffixPath);
            if (File.Exists(orderPath)) File.Delete(orderPath);
        }
    }

    [Fact]
    public async Task CheckAccountAsync_CoalescesConcurrentUncachedFallbackLookups()
    {
        string mfJson = """
        {
            "result": {
                "requestId": "20261014-single-flight",
                "accountAssigned": "TAK",
                "requestDateTime": "14-10-2026 18:00:00"
            }
        }
        """;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelayedHttpMessageHandler(mfJson, entered, gate);
        var clientFactory = new MockHttpClientFactory(new HttpClient(handler) { BaseAddress = new Uri("https://mock.mf.gov.pl/") });
        var cache = new MemoryCache(new MemoryCacheOptions());
        var auditService = new AuditLogChannelService(new EmptyServiceProvider(), NullLogger<AuditLogChannelService>.Instance);
        var budget = new StubMfApiRequestBudget(true);
        using var manager = new MultiDayWhiteListManager(
            clientFactory,
            cache,
            auditService,
            NullLogger<MultiDayWhiteListManager>.Instance,
            budget);

        Task<IResult> first = manager.CheckAccountAsync("5260250995", "94102010260000140201648043", "2026-10-14", "nip", CancellationToken.None);
        await entered.Task;
        Task<IResult> second = manager.CheckAccountAsync("5260250995", "94102010260000140201648043", "2026-10-14", "nip", CancellationToken.None);
        gate.SetResult();

        IResult[] results = await Task.WhenAll(first, second);

        Assert.All(results, r => Assert.Equal(200, (r as IStatusCodeHttpResult)?.StatusCode));
        Assert.Equal(1, handler.CallCount);
        Assert.Equal(1, budget.CallCount);
    }

    [Fact]
    public async Task CheckAccountAsync_CancelsUpstreamCall_WhenSoleCallerCancels()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstreamCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new CancellableHttpMessageHandler(entered, upstreamCancelled);
        var clientFactory = new MockHttpClientFactory(new HttpClient(handler) { BaseAddress = new Uri("https://mock.mf.gov.pl/") });
        var cache = new MemoryCache(new MemoryCacheOptions());
        var auditService = new AuditLogChannelService(new EmptyServiceProvider(), NullLogger<AuditLogChannelService>.Instance);
        using var manager = new MultiDayWhiteListManager(
            clientFactory,
            cache,
            auditService,
            NullLogger<MultiDayWhiteListManager>.Instance,
            new StubMfApiRequestBudget(true));
        using var cts = new CancellationTokenSource();

        Task<IResult> requestTask = manager.CheckAccountAsync(
            "5260250995", "94102010260000140201648043", "2026-10-14", "nip", cts.Token);
        await entered.Task;
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => requestTask);
        await upstreamCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    private sealed class CancellableHttpMessageHandler(
        TaskCompletionSource entered,
        TaskCompletionSource upstreamCancelled) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            }
            catch (OperationCanceledException)
            {
                upstreamCancelled.TrySetResult();
                throw;
            }
        }
    }

    private sealed class DelayedHttpMessageHandler(
        string responseBody,
        TaskCompletionSource entered,
        TaskCompletionSource gate) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            entered.TrySetResult();
            await gate.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class StubMfApiRequestBudget(bool allowed) : IMfApiRequestBudget
    {
        public int CallCount { get; private set; }
        public MfApiRequestCategory? LastCategory { get; private set; }

        public ValueTask<bool> TryAcquireAsync(MfApiRequestCategory category, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            CallCount++;
            LastCategory = category;
            return ValueTask.FromResult(allowed);
        }
    }

    private sealed class ThrowingMfApiRequestBudget : IMfApiRequestBudget
    {
        public ValueTask<bool> TryAcquireAsync(MfApiRequestCategory category, CancellationToken ct)
            => ValueTask.FromException<bool>(new MfApiRequestBudgetUnavailableException("unavailable"));
    }

    private class FakeHttpMessageHandler(string responseBody, System.Net.HttpStatusCode statusCode) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            var response = new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(responseBody, System.Text.Encoding.UTF8, "application/json")
            };
            return Task.FromResult(response);
        }
    }
}
