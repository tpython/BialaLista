namespace WhiteListApi.Tests;

using System.Security.Cryptography;
using System.Text;
using WhiteListApi.Storage;
using Xunit;

public class FlatFileChecksumValidatorTests
{
    [Fact]
    public async Task VerifyArchiveChecksumAsync_AcceptsSha512SumSidecar()
    {
        const string fileName = "20261201.json";
        byte[] source = Encoding.UTF8.GetBytes("flat-file-json");
        byte[] digest = SHA512.HashData(source);
        string sidecar = $"{Convert.ToHexString(digest).ToLowerInvariant()}  {fileName}\n";

        await FlatFileChecksumValidator.VerifyArchiveChecksumAsync(
            new MemoryStream(Encoding.ASCII.GetBytes(sidecar)), fileName, digest, CancellationToken.None);
    }

    [Fact]
    public async Task VerifyArchiveChecksumAsync_RejectsWrongDigest()
    {
        byte[] actualDigest = SHA512.HashData("actual"u8);
        byte[] sidecarDigest = SHA512.HashData("other"u8);
        string sidecar = $"{Convert.ToHexString(sidecarDigest)}  20261201.json\n";

        await Assert.ThrowsAsync<InvalidDataException>(() => FlatFileChecksumValidator.VerifyArchiveChecksumAsync(
            new MemoryStream(Encoding.ASCII.GetBytes(sidecar)), "20261201.json", actualDigest, CancellationToken.None));
    }

    [Fact]
    public async Task VerifyArchiveChecksumAsync_RejectsDifferentFileName()
    {
        byte[] digest = SHA512.HashData("actual"u8);
        string sidecar = $"{Convert.ToHexString(digest)}  20261130.json\n";

        await Assert.ThrowsAsync<InvalidDataException>(() => FlatFileChecksumValidator.VerifyArchiveChecksumAsync(
            new MemoryStream(Encoding.ASCII.GetBytes(sidecar)), "20261201.json", digest, CancellationToken.None));
    }

    [Fact]
    public async Task VerifyBinaryFileAsync_RejectsChangedContent()
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] expectedContent = "original binary"u8.ToArray();
            await File.WriteAllBytesAsync(path, expectedContent);
            string expectedDigest = Convert.ToHexString(SHA512.HashData(expectedContent));

            await FlatFileChecksumValidator.VerifyBinaryFileAsync(path, expectedDigest, CancellationToken.None);
            await File.WriteAllBytesAsync(path, "modified binary"u8.ToArray());

            await Assert.ThrowsAsync<InvalidDataException>(() => FlatFileChecksumValidator.VerifyBinaryFileAsync(
                path, expectedDigest, CancellationToken.None));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task VerifyBinaryFileAsync_RejectsMissingChecksumMetadata()
    {
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, "binary"u8.ToArray());

            await Assert.ThrowsAsync<InvalidDataException>(() => FlatFileChecksumValidator.VerifyBinaryFileAsync(
                path, string.Empty, CancellationToken.None));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
