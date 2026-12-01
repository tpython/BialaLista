namespace WhiteListApi.Tests;

using System.Net;
using WhiteListApi.Services;
using Xunit;

public class WhiteListSyncBackgroundServiceTests
{
    [Fact]
    public void GetRetainedSnapshotDates_UsesTodayAndTwoPreviousWarsawDates()
    {
        var retained = WhiteListSyncBackgroundService.GetRetainedSnapshotDates(
            new DateTime(2026, 3, 1, 0, 5, 0, DateTimeKind.Unspecified));

        Assert.Equal(new[] { "20260227", "20260228", "20260301" }, retained.OrderBy(date => date, StringComparer.Ordinal));
        Assert.True(WhiteListSyncBackgroundService.IsExpiredSnapshotArtifact(".suffix.bin", "20260226", retained));
        Assert.False(WhiteListSyncBackgroundService.IsExpiredSnapshotArtifact(".suffix.bin", "20260227", retained));
        Assert.True(WhiteListSyncBackgroundService.IsExpiredSnapshotArtifact(".blob-pending", "20260226", retained));
        Assert.False(WhiteListSyncBackgroundService.IsExpiredSnapshotArtifact(".suffix.bin.tmp", "20260226", retained));
    }

    [Fact]
    public async Task DownloadFlatFileArchiveAsync_DeadlineCoversBodyRead()
    {
        string path = Path.GetTempFileName();
        try
        {
            using var client = new HttpClient(new StallingResponseHandler())
            {
                Timeout = TimeSpan.FromMilliseconds(50)
            };

            bool downloaded = await WhiteListSyncBackgroundService.DownloadFlatFileArchiveAsync(
                client, "https://mf.test/archive.7z", path, CancellationToken.None);

            Assert.False(downloaded);
            Assert.False(File.Exists(path));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task DownloadFlatFileArchiveAsync_PropagatesHostCancellation()
    {
        string path = Path.GetTempFileName();
        try
        {
            using var client = new HttpClient(new StallingResponseHandler())
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                WhiteListSyncBackgroundService.DownloadFlatFileArchiveAsync(
                    client, "https://mf.test/archive.7z", path, cts.Token));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private sealed class StallingResponseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream())
            });
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
