namespace WhiteListApi.Storage;

using System.Globalization;

internal static class FlatFileMetadataValidator
{
    internal static void Validate(ParsedFlatFileMetadata metadata)
    {
        if (metadata.Iterations != 5000)
            throw new InvalidDataException("Plik MF musi deklarować dokładnie 5000 transformacji SHA-512.");

        if (metadata.TotalHashesCount <= 0)
            throw new InvalidDataException("Metadane nie deklarują skrótów podatników czynnych.");
    }

    internal static void Validate(ParsedFlatFileMetadata metadata, string expectedRawDate)
    {
        Validate(metadata);

        if (metadata.FormatVersion != FlatFileStreamParser.CurrentFormatVersion)
            throw new InvalidDataException("Snapshot ma nieobsługiwaną wersję formatu indeksu.");

        if (!TryParseDate(metadata.GenerationDate, out DateOnly generatedDate))
            throw new InvalidDataException("Nagłówek pliku MF nie zawiera poprawnej daty generowania.");
        if (!TryParseDate(expectedRawDate, out DateOnly expectedDate))
            throw new InvalidDataException("Oczekiwana data snapshotu ma niepoprawny format.");
        if (generatedDate != expectedDate)
            throw new InvalidDataException("Data w nagłówku pliku MF nie zgadza się z datą snapshotu.");

        ValidateSha512(metadata.BinarySha512, "indeksu UInt128");
        ValidateSha512(metadata.SuffixSha512, "suffixów SHA-512");
        ValidateSha512(metadata.OrderSha512, "mapowania kolejności");
    }

    private static bool TryParseDate(string value, out DateOnly date)
    {
        string[] formats = ["yyyy-MM-dd", "yyyyMMdd"];
        return DateOnly.TryParseExact(
            value,
            formats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out date);
    }

    private static void ValidateSha512(string value, string artifact)
    {
        if (value.Length != 128 || !value.All(Uri.IsHexDigit))
            throw new InvalidDataException($"Metadane nie zawierają poprawnej sumy SHA-512 dla {artifact}.");
    }
}
