namespace WhiteListApi.Storage;

internal static class FlatFileMetadataValidator
{
    internal static void Validate(ParsedFlatFileMetadata metadata)
    {
        if (metadata.Iterations != 5000)
            throw new InvalidDataException("Plik MF musi deklarować dokładnie 5000 transformacji SHA-512.");
    }
}
