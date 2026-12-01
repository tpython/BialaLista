namespace WhiteListApi.Tests;

using System.Text;
using System.Security.Cryptography;
using WhiteListApi.Storage;
using Xunit;

public class FlatFileStreamParserTests
{
    [Fact]
    public async Task ParseAndConvertAsync_RejectsMissingTransformationCount()
    {
        string json = $$"""
        {
          "naglowek": { "dataGenerowaniaDanych": "2026-11-30" },
          "skrotyPodatnikowCzynnych": ["{{new string('0', 128)}}"],
          "skrotyPodatnikowZwolnionych": [],
          "maski": []
        }
        """;
        string tempBin = Path.GetTempFileName();
        string suffixPath = tempBin + ".suffix.bin";
        string orderPath = tempBin + ".order.bin";
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                FlatFileStreamParser.ParseAndConvertAsync(stream, tempBin, CancellationToken.None));
        }
        finally
        {
            if (File.Exists(tempBin)) File.Delete(tempBin);
            if (File.Exists(suffixPath)) File.Delete(suffixPath);
            if (File.Exists(orderPath)) File.Delete(orderPath);
        }
    }

    [Fact]
    public async Task ParseAndConvertAsync_RejectsUnsupportedTransformationCount()
    {
        string json = $$"""
        {
          "naglowek": { "dataGenerowaniaDanych": "2026-11-30", "liczbaTransformacji": 4999 },
          "skrotyPodatnikowCzynnych": ["{{new string('0', 128)}}"],
          "skrotyPodatnikowZwolnionych": [],
          "maski": []
        }
        """;
        string tempBin = Path.GetTempFileName();
        string suffixPath = tempBin + ".suffix.bin";
        string orderPath = tempBin + ".order.bin";
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                FlatFileStreamParser.ParseAndConvertAsync(stream, tempBin, CancellationToken.None));
        }
        finally
        {
            if (File.Exists(tempBin)) File.Delete(tempBin);
            if (File.Exists(suffixPath)) File.Delete(suffixPath);
            if (File.Exists(orderPath)) File.Delete(orderPath);
        }
    }

    [Fact]
    public async Task ParseAndConvertAsync_ParsesHeaderMasksAndHashes()
    {
        const string sharedPrefix = "0123456789abcdef0123456789abcdef";
        string firstHash = sharedPrefix + new string('0', 96);
        string collidingHash = sharedPrefix + new string('1', 96);
        string exemptHash = sharedPrefix + new string('f', 96);
        string json = $$"""
        {
          "naglowek": {
            "dataGenerowaniaDanych": "2026-10-14",
            "liczbaTransformacji": 5000
          },
          "skrotyPodatnikowCzynnych": [
            "{{firstHash}}",
            "{{collidingHash}}"
          ],
          "skrotyPodatnikowZwolnionych": [
            "{{exemptHash}}"
          ],
          "maski": [
            "021020YYYYYYYYYYXXXXXXXXXX"
          ]
        }
        """;

        string tempBin = Path.GetTempFileName();
        string suffixPath = tempBin + ".suffix.bin";
        string orderPath = tempBin + ".order.bin";
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            var metadata = await FlatFileStreamParser.ParseAndConvertAsync(stream, tempBin, CancellationToken.None);

            Assert.Equal(5000, metadata.Iterations);
            Assert.Equal("2026-10-14", metadata.GenerationDate);
            Assert.Single(metadata.Masks);
            Assert.Equal("021020YYYYYYYYYYXXXXXXXXXX", metadata.Masks[0]);
            Assert.Equal(3, metadata.TotalHashesCount);

            // Indeks zachowuje 16-bajtowy prefiks; sidecary przechowują pełną resztę SHA-512.
            var fileInfo = new FileInfo(tempBin);
            Assert.Equal(48, fileInfo.Length);
            Assert.Equal(3 * 48, new FileInfo(suffixPath).Length);
            Assert.Equal(3 * sizeof(int), new FileInfo(orderPath).Length);
            Assert.Equal(Convert.ToHexString(SHA512.HashData(Encoding.UTF8.GetBytes(json))),
                Convert.ToHexString(metadata.SourceSha512!));
            Assert.Equal(Convert.ToHexString(SHA512.HashData(await File.ReadAllBytesAsync(tempBin))),
                metadata.BinarySha512);

            using var store = new WhiteListBinaryStore(tempBin, metadata.Iterations, metadata.TotalHashesCount);
            Assert.Equal(3, store.ElementsCount);

            byte[] firstHashBytes = Convert.FromHexString(firstHash);
            byte[] collidingHashBytes = Convert.FromHexString(collidingHash);
            byte[] exemptHashBytes = Convert.FromHexString(exemptHash);
            byte[] missingHashBytes = Convert.FromHexString(sharedPrefix + new string('2', 96));

            Assert.True(store.ContainsFullHash(firstHashBytes));
            Assert.True(store.ContainsFullHash(collidingHashBytes));
            Assert.True(store.ContainsFullHash(exemptHashBytes));
            Assert.False(store.ContainsFullHash(missingHashBytes));
            Assert.True(store.ContainsActiveFullHash(firstHashBytes));
            Assert.True(store.ContainsActiveFullHash(collidingHashBytes));
            Assert.False(store.ContainsActiveFullHash(exemptHashBytes));
        }
        finally
        {
            if (File.Exists(tempBin)) File.Delete(tempBin);
            if (File.Exists(suffixPath)) File.Delete(suffixPath);
            if (File.Exists(orderPath)) File.Delete(orderPath);
        }
    }
}
