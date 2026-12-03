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
            Assert.Equal(WhiteListHashMatch.Active, store.MatchFullHash(firstHashBytes));
            Assert.Equal(WhiteListHashMatch.Active, store.MatchFullHash(collidingHashBytes));
            Assert.Equal(WhiteListHashMatch.Exempt, store.MatchFullHash(exemptHashBytes));
            Assert.Equal(WhiteListHashMatch.None, store.MatchFullHash(missingHashBytes));
        }
        finally
        {
            if (File.Exists(tempBin)) File.Delete(tempBin);
            if (File.Exists(suffixPath)) File.Delete(suffixPath);
            if (File.Exists(orderPath)) File.Delete(orderPath);
        }
    }

    [Fact]
    public async Task ParseAndConvertAsync_MultiRunExternalMerge_ProducesIdenticalOutputAndHandlesNestedHeader()
    {
        string h1 = "ffffffffffffffffffffffffffffffff" + new string('1', 96);
        string h2 = "00000000000000000000000000000001" + new string('2', 96);
        string h3 = "00000000000000000000000000000001" + new string('3', 96);
        string h4 = "88888888888888888888888888888888" + new string('4', 96);
        string h5 = "11111111111111111111111111111111" + new string('5', 96);
        string json = $$"""
        {
          "naglowek": {
            "schemat": { "liczbaTransformacji": 9999 },
            "dataGenerowaniaDanych": "2026-10-14",
            "liczbaTransformacji": 5000
          },
          "skrotyPodatnikowCzynnych": ["{{h1}}", "{{h2}}", "{{h4}}"],
          "skrotyPodatnikowZwolnionych": ["{{h3}}", "{{h5}}"],
          "maski": ["021020YYYYYYYYYYXXXXXXXXXX"]
        }
        """;

        string singleRunBin = Path.GetTempFileName();
        string multiRunBin = Path.GetTempFileName();
        FlatFileArtifactPaths singleArtifacts = FlatFileArtifactPaths.FromBinaryPath(singleRunBin);
        FlatFileArtifactPaths multiArtifacts = FlatFileArtifactPaths.FromBinaryPath(multiRunBin);
        try
        {
            using var s1 = new MemoryStream(Encoding.UTF8.GetBytes(json));
            var singleMeta = await FlatFileStreamParser.ParseAndConvertAsync(s1, singleRunBin, runCapacity: 100, CancellationToken.None);

            using var s2 = new MemoryStream(Encoding.UTF8.GetBytes(json));
            var multiMeta = await FlatFileStreamParser.ParseAndConvertAsync(s2, multiRunBin, runCapacity: 2, CancellationToken.None);

            Assert.Equal(5, multiMeta.TotalHashesCount);
            Assert.Equal(singleMeta.BinarySha512, multiMeta.BinarySha512);
            Assert.Equal(singleMeta.SuffixSha512, multiMeta.SuffixSha512);
            Assert.Equal(singleMeta.OrderSha512, multiMeta.OrderSha512);
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(multiRunBin)!, Path.GetFileName(multiRunBin) + ".run.*.tmp"));

            using var store = new WhiteListBinaryStore(multiRunBin, multiMeta.Iterations, multiMeta.TotalHashesCount);
            Assert.True(store.ContainsActiveFullHash(Convert.FromHexString(h2)));
            Assert.True(store.ContainsFullHash(Convert.FromHexString(h3)));
            Assert.False(store.ContainsActiveFullHash(Convert.FromHexString(h3)));
            Assert.False(store.ContainsActiveFullHash(Convert.FromHexString(h5)));
        }
        finally
        {
            foreach (string path in new[]
            {
                singleRunBin, singleArtifacts.SuffixPath, singleArtifacts.OrderPath,
                multiRunBin, multiArtifacts.SuffixPath, multiArtifacts.OrderPath
            })
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task MatchFullHash_PrioritizesActiveOverExempt_WhenDuplicateExists()
    {
        string duplicateHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" + new string('9', 96);
        string json = $$"""
        {
          "naglowek": {
            "dataGenerowaniaDanych": "2026-10-14",
            "liczbaTransformacji": 5000
          },
          "skrotyPodatnikowZwolnionych": ["{{duplicateHash}}"],
          "skrotyPodatnikowCzynnych": ["{{duplicateHash}}"],
          "maski": []
        }
        """;

        string tempBin = Path.GetTempFileName();
        FlatFileArtifactPaths artifacts = FlatFileArtifactPaths.FromBinaryPath(tempBin);
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            var metadata = await FlatFileStreamParser.ParseAndConvertAsync(stream, tempBin, CancellationToken.None);

            using var store = new WhiteListBinaryStore(tempBin, metadata.Iterations, metadata.TotalHashesCount);
            Assert.Equal(WhiteListHashMatch.Active, store.MatchFullHash(Convert.FromHexString(duplicateHash)));
        }
        finally
        {
            foreach (string path in new[] { tempBin, artifacts.SuffixPath, artifacts.OrderPath })
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }
}
