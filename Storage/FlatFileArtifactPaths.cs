namespace WhiteListApi.Storage;

internal readonly record struct FlatFileArtifactPaths(
    string BinaryPath,
    string SuffixPath,
    string OrderPath)
{
    internal static FlatFileArtifactPaths FromBinaryPath(string binaryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(binaryPath);

        string basePath;
        string temporarySuffix;
        if (binaryPath.EndsWith(".bin.tmp", StringComparison.Ordinal))
        {
            basePath = binaryPath[..^".bin.tmp".Length];
            temporarySuffix = ".tmp";
        }
        else if (binaryPath.EndsWith(".bin", StringComparison.Ordinal))
        {
            basePath = binaryPath[..^".bin".Length];
            temporarySuffix = string.Empty;
        }
        else
        {
            basePath = binaryPath;
            temporarySuffix = string.Empty;
        }

        return new FlatFileArtifactPaths(
            binaryPath,
            basePath + ".suffix.bin" + temporarySuffix,
            basePath + ".order.bin" + temporarySuffix);
    }
}
