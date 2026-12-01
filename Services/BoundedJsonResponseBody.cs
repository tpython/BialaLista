namespace WhiteListApi.Services;

using System.Buffers;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

internal sealed class BoundedJsonResponseBody : IDisposable
{
    public const int DefaultMaxBytes = 1 * 1024 * 1024;

    private readonly byte[] _rawBuffer;
    private readonly int _rawLength;
    private readonly byte[]? _decodedBuffer;
    private readonly int _decodedLength;

    private BoundedJsonResponseBody(byte[] rawBuffer, int rawLength, byte[]? decodedBuffer, int decodedLength)
    {
        _rawBuffer = rawBuffer;
        _rawLength = rawLength;
        _decodedBuffer = decodedBuffer;
        _decodedLength = decodedLength;
    }

    public ReadOnlyMemory<byte> RawBytes => _rawBuffer.AsMemory(0, _rawLength);

    public ReadOnlyMemory<byte> JsonBytes => (_decodedBuffer ?? _rawBuffer).AsMemory(0, _decodedBuffer is null ? _rawLength : _decodedLength);

    public static async ValueTask<BoundedJsonResponseBody> ReadAsync(
        Stream source,
        IEnumerable<string> contentEncodings,
        int maxBytes,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(contentEncodings);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        byte[] rawBuffer = ArrayPool<byte>.Shared.Rent(maxBytes + 1);
        byte[]? decodedBuffer = null;
        bool ownsRaw = true;
        try
        {
            int rawLength = await ReadBoundedAsync(source, rawBuffer, maxBytes, ct);
            string[] encodings = contentEncodings
                .Select(encoding => encoding.Trim())
                .Where(encoding => encoding.Length > 0 && !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (encodings.Length == 0)
            {
                ownsRaw = false;
                return new BoundedJsonResponseBody(rawBuffer, rawLength, null, rawLength);
            }

            decodedBuffer = ArrayPool<byte>.Shared.Rent(maxBytes + 1);
            int decodedLength = await ReadDecodedAsync(rawBuffer, rawLength, decodedBuffer, maxBytes, encodings, ct);
            ownsRaw = false;
            return new BoundedJsonResponseBody(rawBuffer, rawLength, decodedBuffer, decodedLength);
        }
        catch
        {
            if (ownsRaw)
                ArrayPool<byte>.Shared.Return(rawBuffer, clearArray: true);
            if (decodedBuffer is not null)
                ArrayPool<byte>.Shared.Return(decodedBuffer, clearArray: true);
            throw;
        }
    }

    public JsonDocument ParseJsonObjectOrArray()
    {
        ReadOnlyMemory<byte> json = JsonBytes;
        int start = HasUtf8Bom(json.Span) ? 3 : 0;
        JsonDocument document = JsonDocument.Parse(json[start..]);
        if (document.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            return document;

        document.Dispose();
        throw new JsonException("Odpowiedź API MF nie zawiera obiektu ani tablicy JSON na poziomie głównym.");
    }

    public string GetJsonText()
    {
        ReadOnlyMemory<byte> json = JsonBytes;
        int start = HasUtf8Bom(json.Span) ? 3 : 0;
        return Encoding.UTF8.GetString(json.Span[start..]);
    }

    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(_rawBuffer, clearArray: true);
        if (_decodedBuffer is not null)
            ArrayPool<byte>.Shared.Return(_decodedBuffer, clearArray: true);
    }

    private static async Task<int> ReadBoundedAsync(Stream source, byte[] buffer, int maxBytes, CancellationToken ct)
    {
        int length = 0;
        while (length < maxBytes + 1)
        {
            int read = await source.ReadAsync(buffer.AsMemory(length, maxBytes + 1 - length), ct);
            if (read == 0)
                break;

            length += read;
            if (length > maxBytes)
                throw new MfApiResponseTooLargeException(maxBytes);
        }

        return length;
    }

    private static async Task<int> ReadDecodedAsync(
        byte[] rawBuffer,
        int rawLength,
        byte[] decodedBuffer,
        int maxBytes,
        IReadOnlyList<string> encodings,
        CancellationToken ct)
    {
        using var source = new MemoryStream(rawBuffer, 0, rawLength, writable: false, publiclyVisible: true);
        Stream current = source;
        var decoders = new List<Stream>(encodings.Count);
        try
        {
            for (int index = encodings.Count - 1; index >= 0; index--)
            {
                string encoding = encodings[index];
                Stream decoder = encoding.ToLowerInvariant() switch
                {
                    "gzip" or "x-gzip" => new GZipStream(current, CompressionMode.Decompress, leaveOpen: true),
                    "deflate" => new DeflateStream(current, CompressionMode.Decompress, leaveOpen: true),
                    "br" => new BrotliStream(current, CompressionMode.Decompress, leaveOpen: true),
                    _ => throw new InvalidDataException($"Nieobsługiwane kodowanie odpowiedzi API MF: {encoding}.")
                };
                decoders.Add(decoder);
                current = decoder;
            }

            return await ReadBoundedAsync(current, decodedBuffer, maxBytes, ct);
        }
        finally
        {
            for (int index = decoders.Count - 1; index >= 0; index--)
                await decoders[index].DisposeAsync();
        }
    }

    private static bool HasUtf8Bom(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
}

internal sealed class MfApiResponseTooLargeException(int maxBytes)
    : Exception($"Odpowiedź API MF przekracza limit {maxBytes} bajtów.");
