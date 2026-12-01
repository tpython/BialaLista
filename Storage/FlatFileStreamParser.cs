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
    internal const int DefaultRunCapacity = 1_000_000;
    private const int HashHexLength = 128;
    private const int HashPrefixBytes = 16;
    private const int HashSuffixBytes = 48;
    private const int RunRecordBytes = HashPrefixBytes + sizeof(int);
    private const int IndexBufferBytes = 64 * 1024;
    private const int RunStreamBufferBytes = 16_380; // 819 * 20 bytes

    public static Task<ParsedFlatFileMetadata> ParseAndConvertAsync(
        Stream jsonStream,
        string outputBinaryPath,
        CancellationToken ct)
        => ParseAndConvertAsync(jsonStream, outputBinaryPath, DefaultRunCapacity, ct);

    internal static async Task<ParsedFlatFileMetadata> ParseAndConvertAsync(
        Stream jsonStream,
        string outputBinaryPath,
        int runCapacity,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jsonStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputBinaryPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(runCapacity);

        var metadata = new ParsedFlatFileMetadata { FormatVersion = CurrentFormatVersion };
        FlatFileArtifactPaths artifacts = FlatFileArtifactPaths.FromBinaryPath(outputBinaryPath);
        string? outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputBinaryPath));
        if (outputDirectory is not null)
            Directory.CreateDirectory(outputDirectory);

        byte[] jsonBuffer = ArrayPool<byte>.Shared.Rent(IndexBufferBytes);
        byte[] suffixBuffer = ArrayPool<byte>.Shared.Rent(IndexBufferBytes);
        HashIndexRunEntry[]? runBuffer = new HashIndexRunEntry[runCapacity];
        var runFiles = new List<string>();
        using var sourceHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        using var suffixHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        int bytesInBuffer = 0;
        int section = 0;
        int headerDepth = 0;
        bool iterationsFound = false;
        string? currentProperty = null;
        int runCount = 0;
        int totalHashesCount = 0;
        var readerState = new JsonReaderState(new JsonReaderOptions { AllowTrailingCommas = true });

        try
        {
            await using (var suffixStream = new FileStream(
                artifacts.SuffixPath,
                new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = IndexBufferBytes,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                }))
            {
                while (true)
                {
                    int bytesRead = await jsonStream.ReadAsync(
                        jsonBuffer.AsMemory(bytesInBuffer, jsonBuffer.Length - bytesInBuffer), ct);
                    if (bytesRead > 0)
                        sourceHasher.AppendData(jsonBuffer.AsSpan(bytesInBuffer, bytesRead));

                    bytesInBuffer += bytesRead;
                    bool isFinalBlock = bytesRead == 0;
                    var parseState = new ParseLoopState(
                        section, headerDepth, currentProperty, iterationsFound, runCount, totalHashesCount);
                    JsonBufferResult parsed = ParseBuffer(
                        jsonBuffer,
                        bytesInBuffer,
                        isFinalBlock,
                        readerState,
                        ref parseState,
                        metadata,
                        runBuffer,
                        suffixBuffer);
                    section = parseState.Section;
                    headerDepth = parseState.HeaderDepth;
                    currentProperty = parseState.CurrentProperty;
                    iterationsFound = parseState.IterationsFound;
                    runCount = parseState.RunCount;
                    totalHashesCount = parseState.TotalHashesCount;
                    readerState = parsed.State;

                    if (parsed.SuffixBytes > 0)
                    {
                        suffixHasher.AppendData(suffixBuffer.AsSpan(0, parsed.SuffixBytes));
                        await suffixStream.WriteAsync(suffixBuffer.AsMemory(0, parsed.SuffixBytes), ct);
                    }

                    if (runCount == runBuffer.Length)
                    {
                        string runPath = $"{outputBinaryPath}.run.{runFiles.Count}.tmp";
                        runFiles.Add(runPath);
                        await FlushRunAsync(runBuffer, runCount, runPath, ct);
                        runCount = 0;
                    }

                    if (isFinalBlock && parsed.BytesConsumed == bytesInBuffer)
                        break;

                    int leftover = bytesInBuffer - parsed.BytesConsumed;
                    if (leftover > 0)
                        Buffer.BlockCopy(jsonBuffer, parsed.BytesConsumed, jsonBuffer, 0, leftover);
                    bytesInBuffer = leftover;
                    if (isFinalBlock)
                    {
                        // Continue draining remaining buffered JSON tokens with isFinalBlock = true.
                        while (bytesInBuffer > 0)
                        {
                            var finalState = new ParseLoopState(
                                section, headerDepth, currentProperty, iterationsFound, runCount, totalHashesCount);
                            JsonBufferResult finalParsed = ParseBuffer(
                                jsonBuffer,
                                bytesInBuffer,
                                isFinalBlock: true,
                                readerState,
                                ref finalState,
                                metadata,
                                runBuffer,
                                suffixBuffer);
                            section = finalState.Section;
                            headerDepth = finalState.HeaderDepth;
                            currentProperty = finalState.CurrentProperty;
                            iterationsFound = finalState.IterationsFound;
                            runCount = finalState.RunCount;
                            totalHashesCount = finalState.TotalHashesCount;
                            readerState = finalParsed.State;

                            if (finalParsed.SuffixBytes > 0)
                            {
                                suffixHasher.AppendData(suffixBuffer.AsSpan(0, finalParsed.SuffixBytes));
                                await suffixStream.WriteAsync(suffixBuffer.AsMemory(0, finalParsed.SuffixBytes), ct);
                            }

                            if (runCount == runBuffer.Length)
                            {
                                string runPath = $"{outputBinaryPath}.run.{runFiles.Count}.tmp";
                                runFiles.Add(runPath);
                                await FlushRunAsync(runBuffer, runCount, runPath, ct);
                                runCount = 0;
                            }

                            int finalLeftover = bytesInBuffer - finalParsed.BytesConsumed;
                            if (finalLeftover > 0)
                                Buffer.BlockCopy(jsonBuffer, finalParsed.BytesConsumed, jsonBuffer, 0, finalLeftover);
                            bytesInBuffer = finalLeftover;
                            if (finalParsed.BytesConsumed == 0)
                                break;
                        }
                        break;
                    }
                }

                await suffixStream.FlushAsync(ct);
            }

            if (!iterationsFound || metadata.Iterations != 5000)
                throw new InvalidDataException("Nagłówek pliku MF musi zawierać liczbaTransformacji równe 5000.");
            if (totalHashesCount == 0)
                throw new InvalidDataException("Plik MF nie zawiera skrótów podatników.");

            metadata.SourceSha512 = sourceHasher.GetHashAndReset();
            metadata.SuffixSha512 = Convert.ToHexString(suffixHasher.GetHashAndReset());
            metadata.TotalHashesCount = totalHashesCount;

            if (runFiles.Count == 0)
            {
                Array.Sort(runBuffer, 0, runCount);
                (metadata.BinarySha512, metadata.OrderSha512) = await WriteSingleSortedRunAsync(
                    runBuffer, runCount, artifacts, ct);
            }
            else
            {
                if (runCount > 0)
                {
                    string runPath = $"{outputBinaryPath}.run.{runFiles.Count}.tmp";
                    runFiles.Add(runPath);
                    await FlushRunAsync(runBuffer, runCount, runPath, ct);
                }

                // Release the sort buffer before opening merge streams to minimize peak memory.
                runBuffer = null;
                (metadata.BinarySha512, metadata.OrderSha512) = await MergeSortedRunsAsync(
                    runFiles, artifacts, ct);
            }

            return metadata;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(jsonBuffer, clearArray: true);
            ArrayPool<byte>.Shared.Return(suffixBuffer, clearArray: true);
            foreach (string runPath in runFiles)
            {
                try
                {
                    if (File.Exists(runPath))
                        File.Delete(runPath);
                }
                catch
                {
                    // Best-effort cleanup of temporary merge runs.
                }
            }
        }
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
        ref ParseLoopState state,
        ParsedFlatFileMetadata metadata,
        HashIndexRunEntry[] runBuffer,
        byte[] suffixBuffer)
    {
        var reader = new Utf8JsonReader(buffer.AsSpan(0, bytesInBuffer), isFinalBlock, readerState);
        int suffixBytes = 0;
        long lastConsumed = 0;
        JsonReaderState lastState = readerState;

        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    if (state.Section == 0)
                    {
                        if (reader.ValueTextEquals("naglowek"u8))
                        {
                            state.Section = 1;
                            state.HeaderDepth = 0;
                        }
                        else if (reader.ValueTextEquals("skrotyPodatnikowCzynnych"u8))
                        {
                            state.Section = 2;
                        }
                        else if (reader.ValueTextEquals("skrotyPodatnikowZwolnionych"u8))
                        {
                            state.Section = 3;
                        }
                        else if (reader.ValueTextEquals("maski"u8))
                        {
                            state.Section = 4;
                        }
                    }
                    else if (state.Section == 1 && state.HeaderDepth == 1)
                    {
                        state.CurrentProperty = reader.GetString();
                    }
                    break;

                case JsonTokenType.StartObject when state.Section == 1:
                    state.HeaderDepth++;
                    break;

                // Keep both MF groups, with the active status packed into the order sidecar.
                case JsonTokenType.String when state.Section is 2 or 3:
                {
                    if (state.TotalHashesCount == int.MaxValue)
                        throw new InvalidDataException("Plik MF zawiera więcej skrótów, niż obsługuje indeks.");
                    if (suffixBytes + HashSuffixBytes > suffixBuffer.Length)
                        throw new InvalidDataException("Bufor suffixów jest za mały dla bloku JSON.");

                    ReadOnlySpan<byte> hex = reader.ValueSpan;
                    UInt128 prefix = ParseFullHash(hex, suffixBuffer.AsSpan(suffixBytes, HashSuffixBytes));
                    // The sign bit marks active taxpayers; the remaining 31 bits hold the source index.
                    int encodedSourceIndex = state.TotalHashesCount | (state.Section == 2 ? int.MinValue : 0);
                    runBuffer[state.RunCount++] = new HashIndexRunEntry(prefix, encodedSourceIndex);
                    state.TotalHashesCount++;
                    suffixBytes += HashSuffixBytes;
                    break;
                }

                case JsonTokenType.String when state.Section == 4:
                    metadata.Masks.Add(reader.GetString() ?? string.Empty);
                    break;

                case JsonTokenType.String when state.Section == 1 && state.HeaderDepth == 1 && state.CurrentProperty == "liczbaTransformacji":
                    if (!int.TryParse(reader.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out int stringIterations))
                        throw new InvalidDataException("Pole liczbaTransformacji w nagłówku pliku MF ma nieprawidłową wartość.");
                    metadata.Iterations = stringIterations;
                    state.IterationsFound = true;
                    break;

                case JsonTokenType.String when state.Section == 1 && state.HeaderDepth == 1 && state.CurrentProperty == "dataGenerowaniaDanych":
                    metadata.GenerationDate = reader.GetString() ?? string.Empty;
                    break;

                case JsonTokenType.Number when state.Section == 1 && state.HeaderDepth == 1 && state.CurrentProperty == "liczbaTransformacji":
                    if (!reader.TryGetInt32(out int numericIterations))
                        throw new InvalidDataException("Pole liczbaTransformacji w nagłówku pliku MF ma nieprawidłową wartość.");
                    metadata.Iterations = numericIterations;
                    state.IterationsFound = true;
                    break;

                case JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null or JsonTokenType.StartObject or JsonTokenType.StartArray
                    when state.Section == 1 && state.HeaderDepth == 1 && state.CurrentProperty == "liczbaTransformacji":
                    throw new InvalidDataException("Pole liczbaTransformacji w nagłówku pliku MF ma nieprawidłowy typ.");

                case JsonTokenType.EndObject when state.Section == 1:
                    state.HeaderDepth--;
                    state.CurrentProperty = null;
                    if (state.HeaderDepth <= 0)
                    {
                        state.Section = 0;
                        state.HeaderDepth = 0;
                    }
                    break;

                case JsonTokenType.EndArray when state.Section is 2 or 3 or 4:
                    state.Section = 0;
                    break;
            }

            lastConsumed = reader.BytesConsumed;
            lastState = reader.CurrentState;
            if (state.RunCount == runBuffer.Length)
                break;
        }

        if (state.RunCount < runBuffer.Length)
        {
            lastConsumed = reader.BytesConsumed;
            lastState = reader.CurrentState;
        }

        return new JsonBufferResult((int)lastConsumed, suffixBytes, lastState);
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

    private static async Task FlushRunAsync(
        HashIndexRunEntry[] runBuffer,
        int count,
        string runPath,
        CancellationToken ct)
    {
        Array.Sort(runBuffer, 0, count);
        byte[] ioBuffer = ArrayPool<byte>.Shared.Rent(IndexBufferBytes);
        int capacity = ioBuffer.Length - (ioBuffer.Length % RunRecordBytes);
        int bufferedBytes = 0;

        try
        {
            await using var stream = new FileStream(
                runPath,
                new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = IndexBufferBytes,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                });

            for (int i = 0; i < count; i++)
            {
                if (bufferedBytes + RunRecordBytes > capacity)
                {
                    await stream.WriteAsync(ioBuffer.AsMemory(0, bufferedBytes), ct);
                    bufferedBytes = 0;
                }

                HashIndexRunEntry entry = runBuffer[i];
                UInt128 prefix = entry.Prefix;
                MemoryMarshal.Write(ioBuffer.AsSpan(bufferedBytes, HashPrefixBytes), in prefix);
                BinaryPrimitives.WriteInt32LittleEndian(
                    ioBuffer.AsSpan(bufferedBytes + HashPrefixBytes, sizeof(int)),
                    entry.EncodedSourceIndex);
                bufferedBytes += RunRecordBytes;
            }

            if (bufferedBytes > 0)
                await stream.WriteAsync(ioBuffer.AsMemory(0, bufferedBytes), ct);

            await stream.FlushAsync(ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(ioBuffer, clearArray: true);
        }
    }

    private static async Task<(string BinarySha512, string OrderSha512)> WriteSingleSortedRunAsync(
        HashIndexRunEntry[] entries,
        int count,
        FlatFileArtifactPaths artifacts,
        CancellationToken ct)
    {
        await using var writer = new IndexedOutputWriter(artifacts);
        for (int i = 0; i < count; i++)
            await writer.WriteAsync(entries[i], ct);
        return await writer.CompleteAsync(ct);
    }

    private static async Task<(string BinarySha512, string OrderSha512)> MergeSortedRunsAsync(
        IReadOnlyList<string> runFiles,
        FlatFileArtifactPaths artifacts,
        CancellationToken ct)
    {
        var readers = new List<RunReader>(runFiles.Count);
        var queue = new PriorityQueue<RunReader, HashIndexRunEntry>(runFiles.Count);

        try
        {
            foreach (string runFile in runFiles)
            {
                var reader = new RunReader(runFile);
                readers.Add(reader);
                if (await reader.TryReadNextAsync(ct) is HashIndexRunEntry first)
                    queue.Enqueue(reader, first);
            }

            await using var writer = new IndexedOutputWriter(artifacts);
            while (queue.TryDequeue(out RunReader? reader, out HashIndexRunEntry entry))
            {
                await writer.WriteAsync(entry, ct);
                if (await reader.TryReadNextAsync(ct) is HashIndexRunEntry next)
                    queue.Enqueue(reader, next);
            }

            return await writer.CompleteAsync(ct);
        }
        finally
        {
            foreach (RunReader reader in readers)
                await reader.DisposeAsync();
        }
    }

    private sealed class IndexedOutputWriter(FlatFileArtifactPaths artifacts) : IAsyncDisposable
    {
        private readonly FileStream _binaryStream = CreateWriteStream(artifacts.BinaryPath);
        private readonly FileStream _orderStream = CreateWriteStream(artifacts.OrderPath);
        private readonly byte[] _binaryBuffer = ArrayPool<byte>.Shared.Rent(IndexBufferBytes);
        private readonly byte[] _orderBuffer = ArrayPool<byte>.Shared.Rent(IndexBufferBytes);
        private readonly IncrementalHash _binaryHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        private readonly IncrementalHash _orderHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        private int _binaryBytes;
        private int _orderBytes;

        public async ValueTask WriteAsync(HashIndexRunEntry entry, CancellationToken ct)
        {
            int binaryCapacity = _binaryBuffer.Length - (_binaryBuffer.Length % HashPrefixBytes);
            int orderCapacity = _orderBuffer.Length - (_orderBuffer.Length % sizeof(int));

            if (_binaryBytes + HashPrefixBytes > binaryCapacity)
            {
                await WriteHashedBufferAsync(_binaryStream, _binaryHasher, _binaryBuffer, _binaryBytes, ct);
                _binaryBytes = 0;
            }
            if (_orderBytes + sizeof(int) > orderCapacity)
            {
                await WriteHashedBufferAsync(_orderStream, _orderHasher, _orderBuffer, _orderBytes, ct);
                _orderBytes = 0;
            }

            UInt128 prefix = entry.Prefix;
            MemoryMarshal.Write(_binaryBuffer.AsSpan(_binaryBytes, HashPrefixBytes), in prefix);
            _binaryBytes += HashPrefixBytes;
            BinaryPrimitives.WriteInt32LittleEndian(
                _orderBuffer.AsSpan(_orderBytes, sizeof(int)),
                entry.EncodedSourceIndex);
            _orderBytes += sizeof(int);
        }

        public async Task<(string BinarySha512, string OrderSha512)> CompleteAsync(CancellationToken ct)
        {
            if (_binaryBytes > 0)
            {
                await WriteHashedBufferAsync(_binaryStream, _binaryHasher, _binaryBuffer, _binaryBytes, ct);
                _binaryBytes = 0;
            }
            if (_orderBytes > 0)
            {
                await WriteHashedBufferAsync(_orderStream, _orderHasher, _orderBuffer, _orderBytes, ct);
                _orderBytes = 0;
            }

            await _binaryStream.FlushAsync(ct);
            await _orderStream.FlushAsync(ct);
            return (Convert.ToHexString(_binaryHasher.GetHashAndReset()), Convert.ToHexString(_orderHasher.GetHashAndReset()));
        }

        public async ValueTask DisposeAsync()
        {
            await _binaryStream.DisposeAsync();
            await _orderStream.DisposeAsync();
            _binaryHasher.Dispose();
            _orderHasher.Dispose();
            ArrayPool<byte>.Shared.Return(_binaryBuffer, clearArray: true);
            ArrayPool<byte>.Shared.Return(_orderBuffer, clearArray: true);
        }
    }

    private static FileStream CreateWriteStream(string path) => new(
        path,
        new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = IndexBufferBytes,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });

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

    private sealed class RunReader(string path) : IAsyncDisposable
    {
        private readonly FileStream _stream = new(
            path,
            new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                BufferSize = RunStreamBufferBytes,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            });
        private readonly byte[] _buffer = ArrayPool<byte>.Shared.Rent(RunStreamBufferBytes);
        private int _offset;
        private int _length;

        public async ValueTask<HashIndexRunEntry?> TryReadNextAsync(CancellationToken ct)
        {
            if (_offset + RunRecordBytes > _length)
            {
                int leftover = _length - _offset;
                if (leftover > 0)
                    Buffer.BlockCopy(_buffer, _offset, _buffer, 0, leftover);
                _offset = 0;
                _length = leftover;

                while (_length < RunRecordBytes)
                {
                    int read = await _stream.ReadAsync(_buffer.AsMemory(_length, RunStreamBufferBytes - _length), ct);
                    if (read == 0)
                    {
                        if (_length > 0)
                            throw new InvalidDataException("Tymczasowy plik sortowania ma niepełny rekord.");
                        return null;
                    }
                    _length += read;
                }
            }

            ReadOnlySpan<byte> record = _buffer.AsSpan(_offset, RunRecordBytes);
            UInt128 prefix = MemoryMarshal.Read<UInt128>(record[..HashPrefixBytes]);
            int encodedSourceIndex = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(HashPrefixBytes, sizeof(int)));
            _offset += RunRecordBytes;
            return new HashIndexRunEntry(prefix, encodedSourceIndex);
        }

        public async ValueTask DisposeAsync()
        {
            await _stream.DisposeAsync();
            ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct HashIndexRunEntry(UInt128 Prefix, int EncodedSourceIndex) : IComparable<HashIndexRunEntry>
    {
        public int CompareTo(HashIndexRunEntry other)
        {
            int prefixComparison = Prefix.CompareTo(other.Prefix);
            return prefixComparison != 0
                ? prefixComparison
                : (EncodedSourceIndex & int.MaxValue).CompareTo(other.EncodedSourceIndex & int.MaxValue);
        }
    }

    private struct ParseLoopState(
        int section,
        int headerDepth,
        string? currentProperty,
        bool iterationsFound,
        int runCount,
        int totalHashesCount)
    {
        public int Section = section;
        public int HeaderDepth = headerDepth;
        public string? CurrentProperty = currentProperty;
        public bool IterationsFound = iterationsFound;
        public int RunCount = runCount;
        public int TotalHashesCount = totalHashesCount;
    }

    private readonly record struct JsonBufferResult(int BytesConsumed, int SuffixBytes, JsonReaderState State);
}
