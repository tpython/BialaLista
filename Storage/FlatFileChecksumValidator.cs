namespace WhiteListApi.Storage;

using System.Buffers;
using System.Security.Cryptography;
using System.Text;

internal static class FlatFileChecksumValidator
{
    private const int MaxChecksumSidecarBytes = 4096;
    private const int Sha512DigestBytes = 64;
    private const int Sha512HexCharacters = Sha512DigestBytes * 2;

    internal static async Task VerifyArchiveChecksumAsync(
        Stream checksumStream,
        string expectedFileName,
        byte[] actualSha512,
        CancellationToken ct)
    {
        if (actualSha512.Length != Sha512DigestBytes)
            throw new InvalidDataException("Skrót SHA-512 pliku JSON ma nieprawidłową długość.");

        byte[] sidecar = await ReadBoundedAsync(checksumStream, MaxChecksumSidecarBytes, ct);
        string line = Encoding.ASCII.GetString(sidecar);
        if (line.EndsWith("\r\n", StringComparison.Ordinal))
            line = line[..^2];
        else if (line.EndsWith('\n') || line.EndsWith('\r'))
            line = line[..^1];

        if (line.Contains('\r') || line.Contains('\n')
            || line.Length <= Sha512HexCharacters + 2
            || line[Sha512HexCharacters] != ' '
            || line[Sha512HexCharacters + 1] != ' ')
        {
            throw new InvalidDataException("Plik sumy kontrolnej nie ma formatu sha512sum.");
        }

        string encodedChecksum = line[..Sha512HexCharacters];
        if (!encodedChecksum.All(Uri.IsHexDigit))
            throw new InvalidDataException("Plik sumy kontrolnej zawiera niepoprawny skrót SHA-512.");

        string checksumFileName = line[(Sha512HexCharacters + 2)..];
        if (checksumFileName.StartsWith('*'))
            checksumFileName = checksumFileName[1..];
        if (!string.Equals(checksumFileName, expectedFileName, StringComparison.Ordinal))
            throw new InvalidDataException("Plik sumy kontrolnej wskazuje inny plik JSON.");

        byte[] expectedSha512 = Convert.FromHexString(encodedChecksum);
        if (!CryptographicOperations.FixedTimeEquals(expectedSha512, actualSha512))
            throw new InvalidDataException("Suma kontrolna SHA-512 pliku JSON jest niezgodna.");
    }

    internal static async Task VerifyBinaryFileAsync(string path, string expectedSha512Hex, CancellationToken ct)
    {
        if (expectedSha512Hex.Length != Sha512HexCharacters
            || !expectedSha512Hex.All(Uri.IsHexDigit))
        {
            throw new InvalidDataException("Metadane nie zawierają poprawnej sumy SHA-512 pliku binarnego.");
        }

        byte[] expectedSha512 = Convert.FromHexString(expectedSha512Hex);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            while (true)
            {
                int bytesRead = await stream.ReadAsync(buffer.AsMemory(), ct);
                if (bytesRead == 0)
                    break;
                hasher.AppendData(buffer.AsSpan(0, bytesRead));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        byte[] actualSha512 = hasher.GetHashAndReset();
        if (!CryptographicOperations.FixedTimeEquals(expectedSha512, actualSha512))
            throw new InvalidDataException("Suma kontrolna SHA-512 pliku binarnego jest niezgodna.");
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var content = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(512);
        try
        {
            while (true)
            {
                int bytesRead = await stream.ReadAsync(buffer.AsMemory(), ct);
                if (bytesRead == 0)
                    return content.ToArray();
                if (content.Length + bytesRead > maxBytes)
                    throw new InvalidDataException("Plik sumy kontrolnej przekracza dozwolony rozmiar.");
                content.Write(buffer, 0, bytesRead);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
