namespace WhiteListApi.Tests;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using WhiteListApi.Services;
using Xunit;

public sealed class AuditLogChannelServiceTests
{
    [Fact]
    public void TryEnqueue_WhenChannelIsFull_ReturnsImmediatelyAndCountsDrop()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var audit = new AuditLogChannelService(
            services, NullLogger<AuditLogChannelService>.Instance, channelCapacity: 1);
        var first = CreateEntry("first");
        var dropped = CreateEntry("dropped");

        Assert.True(audit.TryEnqueue(first));
        Assert.False(audit.TryEnqueue(dropped));
        Assert.Equal(1, audit.DroppedEntryCount);
    }

    private static AuditLogEntry CreateEntry(string requestId)
        => new(requestId, "2026-12-01T00:00:00Z", "2026-12-01", "1234567890", "12345678901234567890123456", "NIE", "LOCAL_BIN");
}
