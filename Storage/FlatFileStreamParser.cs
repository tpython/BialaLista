namespace WhiteListApi.Storage;

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

public sealed class ParsedFlatFileMetadata
{
    public int FormatVersion { get; set; }
    public int Iterations { get; set; } = 5000;
    public string GenerationDate { get; set; } = string.Empty;
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public List<string> Masks { get; } = [];
    public int TotalHashesCount { get; set; }
    /// <summary>SHA-512 checksum of the sorted UInt128 prefix index.</summary>
    public string BinarySha512 { get; set; } = string.Empty;
    /// <summary>SHA-512 checksum of the 48-byte suffix records in source order.</summary>
    public string SuffixSha512 { get; set; } = string.Empty;
    /// <summary>SHA-512 checksum of the sorted-index to source-record mapping.</summary>
    public string OrderSha512 { get; set; } = string.Empty;
    internal byte[]? SourceSha512 { get; set; }
}

public static class FlatFileStreamParser
{
    public const int CurrentFormatVersion = 3;
    private const int HashHexLength = 128;
    private const int HashPrefixBytes = 16;
    private const int HashSuffixBytes = 48;
    private const int IndexBufferBytes = 64 * 1024;

    public static async Task<ParsedFlatFileMetadata> ParseAndConvertAsync(
        Stream jsonStream,
        string outputBinaryPath,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jsonStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputBinaryPath);

        var metadata = new ParsedFlatFileMetadata { FormatVersion = CurrentFormatVersion };
        var hashes = new List<HashIndexEntry>(capacity: 6_500_000);
        FlatFileArtifactPaths artifacts = FlatFileArtifactPaths.FromBinaryPath(outputBinaryPath);
        string? outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputBinaryPath));
        if (outputDirectory is not null)
            Directory.CreateDirectory(outputDirectory);

        byte[] jsonBuffer = ArrayPool<byte>.Shared.Rent(IndexBufferBytes);
        byte[] suffixBuffer = ArrayPool<byte>.Shared.Rent(IndexBufferBytes);
        using var sourceHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        using var suffixHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        int bytesInBuffer = 0;
        int section = 0;
        bool iterationsFound = false;
        string? currentProperty = null;
        var readerState = new JsonReaderState(new JsonReaderOptions { AllowTrailingCommas = true });

        try
        {
            await using var suffixStream = new FileStream(
                artifacts.SuffixPath,
                new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = IndexBufferBytes,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                });

            while (true)
            {
                int bytesRead = await jsonStream.ReadAsync(
                    jsonBuffer.AsMemory(bytesInBuffer, jsonBuffer.Length - bytesInBuffer), ct);
                if (bytesRead > 0)
                    sourceHasher.AppendData(jsonBuffer.AsSpan(bytesInBuffer, bytesRead));

                bytesInBuffer += bytesRead;
                bool isFinalBlock = bytesRead == 0;
                JsonBufferResult parsed = ParseBuffer(
                    jsonBuffer,
                    bytesInBuffer,
                    isFinalBlock,
                    readerState,
                    ref section,
                    ref currentProperty,
                    ref iterationsFound,
                    metadata,
                    hashes,
                    suffixBuffer);
                readerState = parsed.State;

                if (parsed.SuffixBytes > 0)
                {
                    suffixHasher.AppendData(suffixBuffer.AsSpan(0, parsed.SuffixBytes));
                    await suffixStream.WriteAsync(suffixBuffer.AsMemory(0, parsed.SuffixBytes), ct);
                }

                if (isFinalBlock)
                    break;

                int leftover = bytesInBuffer - parsed.BytesConsumed;
                if (leftover > 0)
                    Buffer.BlockCopy(jsonBuffer, parsed.BytesConsumed, jsonBuffer, 0, leftover);
                bytesInBuffer = leftover;
            }

            await suffixStream.FlushAsync(ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(jsonBuffer, clearArray: true);
            ArrayPool<byte>.Shared.Return(suffixBuffer, clearArray: true);
        }

        if (!iterationsFound || metadata.Iterations != 5000)
            throw new InvalidDataException("Nagłówek pliku MF musi zawierać liczbaTransformacji równe 5000.");
        if (hashes.Count == 0)
            throw new InvalidDataException("Plik MF nie zawiera skrótów podatników czynnych.");

        metadata.SourceSha512 = sourceHasher.GetHashAndReset();
        metadata.SuffixSha512 = Convert.ToHexString(suffixHasher.GetHashAndReset());
        metadata.TotalHashesCount = hashes.Count;
        hashes.Sort(static (left, right) =>
        {
            int prefixComparison = left.Prefix.CompareTo(right.Prefix);
            return prefixComparison != 0 ? prefixComparison : left.SourceIndex.CompareTo(right.SourceIndex);
        });

        (metadata.BinarySha512, metadata.OrderSha512) = await WriteSortedIndexAsync(
            hashes, artifacts, ct);
        return metadata;
    }

    public static UInt128 ParseHex(ReadOnlySpan<byte> hex32)
    {
        if (hex32.Length != 32)
            throw new InvalidDataException("Skrót MF musi zawierać co najmniej 32 znaki hex.");

        Span<byte> bytes = stackalloc byte[16];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = ParseHexByte(hex32[i * 2], hex32[(i * 2) + 1]);
        return BinaryPrimitives.ReadUInt128BigEndian(bytes);
    }

    private static JsonBufferResult ParseBuffer(
        byte[] buffer,
        int bytesInBuffer,
        bool isFinalBlock,
        JsonReaderState readerState,
        ref int section,
        ref string? currentProperty,
        ref bool iterationsFound,
        ParsedFlatFileMetadata metadata,
        List<HashIndexEntry> hashes,
        byte[] suffixBuffer)
    {
        var reader = new Utf8JsonReader(buffer.AsSpan(0, bytesInBuffer), isFinalBlock, readerState);
        int suffixBytes = 0;

        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    if (reader.ValueTextEquals("naglowek"u8)) section = 1;
                    else if (reader.ValueTextEquals("skrotyPodatnikowCzynnych"u8)) section = 2;
                    else if (reader.ValueTextEquals("skrotyPodatnikowZwolnionych"u8)) section = 3;
                    else if (reader.ValueTextEquals("maski"u8)) section = 4;
                    else if (section == 1) currentProperty = reader.GetString();
                    break;

                // Keep both MF groups, with the active status packed into the order sidecar.
                case JsonTokenType.String when section is 2 or 3:
                {
                    if (hashes.Count == int.MaxValue)
                        throw new InvalidDataException("Plik MF zawiera więcej skrótów, niż obsługuje indeks.");
                    if (suffixBytes + HashSuffixBytes > suffixBuffer.Length)
                        throw new InvalidDataException("Bufor suffixów jest za mały dla bloku JSON.");

                    ReadOnlySpan<byte> hex = reader.ValueSpan;
                    UInt128 prefix = ParseFullHash(hex, suffixBuffer.AsSpan(suffixBytes, HashSuffixBytes));
                    hashes.Add(new HashIndexEntry(prefix, hashes.Count, IsActive: section == 2));
                    suffixBytes += HashSuffixBytes;
                    break;
                }

                case JsonTokenType.String when section == 4:
                    metadata.Masks.Add(reader.GetString() ?? string.Empty);
                    break;

                case JsonTokenType.String when section == 1 && currentProperty == "liczbaTransformacji":
                    if (!int.TryParse(reader.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out int stringIterations))
                        throw new InvalidDataException("Pole liczbaTransformacji w nagłówku pliku MF ma nieprawidłową wartość.");
                    metadata.Iterations = stringIterations;
                    iterationsFound = true;
                    break;

                case JsonTokenType.String when section == 1 && currentProperty == "dataGenerowaniaDanych":
                    metadata.GenerationDate = reader.GetString() ?? string.Empty;
                    break;

                case JsonTokenType.Number when section == 1 && currentProperty == "liczbaTransformacji":
                    if (!reader.TryGetInt32(out int numericIterations))
                        throw new InvalidDataException("Pole liczbaTransformacji w nagłówku pliku MF ma nieprawidłową wartość.");
                    metadata.Iterations = numericIterations;
                    iterationsFound = true;
                    break;

                case JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null or JsonTokenType.StartObject or JsonTokenType.StartArray
                    when section == 1 && currentProperty == "liczbaTransformacji":
                    throw new InvalidDataException("Pole liczbaTransformacji w nagłówku pliku MF ma nieprawidłowy typ.");

                case JsonTokenType.EndObject when section == 1:
                    section = 0;
                    currentProperty = null;
                    break;

                case JsonTokenType.EndArray when section is 2 or 3 or 4:
                    section = 0;
                    break;
            }
        }

        return new JsonBufferResult((int)reader.BytesConsumed, suffixBytes, reader.CurrentState);
    }

    private static UInt128 ParseFullHash(ReadOnlySpan<byte> hex128, Span<byte> suffix48)
    {
        if (hex128.Length != HashHexLength)
            throw new InvalidDataException("Każdy skrót podatnika w pliku MF musi mieć 128 znaków hex.");
        if (suffix48.Length < HashSuffixBytes)
            throw new ArgumentException("Bufor suffixu musi mieć co najmniej 48 bajtów.", nameof(suffix48));

        Span<byte> prefixBytes = stackalloc byte[16];
        for (int index = 0; index < 64; index++)
        {
            byte value = ParseHexByte(hex128[index * 2], hex128[(index * 2) + 1]);
            if (index < prefixBytes.Length)
                prefixBytes[index] = value;
            else
                suffix48[index - prefixBytes.Length] = value;
        }

        return BinaryPrimitives.ReadUInt128BigEndian(prefixBytes);
    }

    private static byte ParseHexByte(byte high, byte low)
        => (byte)((ParseHexNibble(high) << 4) | ParseHexNibble(low));

    private static int ParseHexNibble(byte value)
    {
        if (value is >= (byte)'0' and <= (byte)'9')
            return value - '0';
        if (value is >= (byte)'a' and <= (byte)'f')
            return value - 'a' + 10;
        if (value is >= (byte)'A' and <= (byte)'F')
            return value - 'A' + 10;
        throw new InvalidDataException("Skrót MF zawiera znak spoza alfabetu hex.");
    }

    private static async Task<(string BinarySha512, string OrderSha512)> WriteSortedIndexAsync(
        List<HashIndexEntry> hashes,
        FlatFileArtifactPaths artifacts,
        CancellationToken ct)
    {
        byte[] binaryBuffer = ArrayPool<byte>.Shared.Rent(IndexBufferBytes);
        byte[] orderBuffer = ArrayPool<byte>.Shared.Rent(IndexBufferBytes);
        int binaryBufferCapacity = binaryBuffer.Length - (binaryBuffer.Length % HashPrefixBytes);
        int orderBufferCapacity = orderBuffer.Length - (orderBuffer.Length % sizeof(int));
        using var binaryHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        using var orderHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        int binaryBytes = 0;
        int orderBytes = 0;

        try
        {
            await using var binaryStream = new FileStream(
                artifacts.BinaryPath,
                new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = IndexBufferBytes,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                });
            await using var orderStream = new FileStream(
                artifacts.OrderPath,
                new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = IndexBufferBytes,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                });

            foreach (HashIndexEntry entry in hashes)
            {
                if (binaryBytes + HashPrefixBytes > binaryBufferCapacity)
                {
                    await WriteHashedBufferAsync(binaryStream, binaryHasher, binaryBuffer, binaryBytes, ct);
                    binaryBytes = 0;
                }
                if (orderBytes + sizeof(int) > orderBufferCapacity)
                {
                    await WriteHashedBufferAsync(orderStream, orderHasher, orderBuffer, orderBytes, ct);
                    orderBytes = 0;
                }

                UInt128 prefix = entry.Prefix;
                MemoryMarshal.Write(binaryBuffer.AsSpan(binaryBytes, HashPrefixBytes), in prefix);
                binaryBytes += HashPrefixBytes;
                // The sign bit marks active taxpayers; the remaining 31 bits hold the source index.
                // The parser rejects a count above int.MaxValue, so the index never uses that bit.
                int encodedSourceIndex = entry.SourceIndex | (entry.IsActive ? int.MinValue : 0);
                BinaryPrimitives.WriteInt32LittleEndian(orderBuffer.AsSpan(orderBytes, sizeof(int)), encodedSourceIndex);
                orderBytes += sizeof(int);

                if (binaryBytes == binaryBufferCapacity)
                {
                    await WriteHashedBufferAsync(binaryStream, binaryHasher, binaryBuffer, binaryBytes, ct);
                    binaryBytes = 0;
                }
                if (orderBytes == orderBufferCapacity)
                {
                    await WriteHashedBufferAsync(orderStream, orderHasher, orderBuffer, orderBytes, ct);
                    orderBytes = 0;
                }
            }

            if (binaryBytes > 0)
                await WriteHashedBufferAsync(binaryStream, binaryHasher, binaryBuffer, binaryBytes, ct);
            if (orderBytes > 0)
                await WriteHashedBufferAsync(orderStream, orderHasher, orderBuffer, orderBytes, ct);

            await binaryStream.FlushAsync(ct);
            await orderStream.FlushAsync(ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(binaryBuffer, clearArray: true);
            ArrayPool<byte>.Shared.Return(orderBuffer, clearArray: true);
        }

        return (Convert.ToHexString(binaryHasher.GetHashAndReset()), Convert.ToHexString(orderHasher.GetHashAndReset()));
    }

    private static async Task WriteHashedBufferAsync(
        FileStream stream,
        IncrementalHash hasher,
        byte[] buffer,
        int length,
        CancellationToken ct)
    {
        hasher.AppendData(buffer.AsSpan(0, length));
        await stream.WriteAsync(buffer.AsMemory(0, length), ct);
    }

    private readonly record struct HashIndexEntry(UInt128 Prefix, int SourceIndex, bool IsActive);
    private readonly record struct JsonBufferResult(int BytesConsumed, int SuffixBytes, JsonReaderState State);
}
