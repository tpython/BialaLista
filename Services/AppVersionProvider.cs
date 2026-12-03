namespace WhiteListApi.Services;

using System.Reflection;

/// <summary>
/// Odczytuje wersję aplikacji z pliku VERSION lub metadanych zestawu.
/// </summary>
internal static class AppVersionProvider
{
    public const string VersionFileName = "VERSION";

    public static string GetVersion(string? contentRootPath = null, string? baseDirectory = null)
    {
        string resolvedBaseDir = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : baseDirectory;

        if (TryReadVersionFile(resolvedBaseDir, out string? version))
            return version!;

        if (!string.IsNullOrWhiteSpace(contentRootPath)
            && !string.Equals(contentRootPath, resolvedBaseDir, StringComparison.OrdinalIgnoreCase)
            && TryReadVersionFile(contentRootPath, out version))
        {
            return version!;
        }

        return GetAssemblyVersion(typeof(AppVersionProvider).Assembly);
    }

    internal static string GetAssemblyVersion(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        string? informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(informational))
        {
            int metadataIndex = informational.IndexOf('+');
            string trimmed = (metadataIndex >= 0 ? informational[..metadataIndex] : informational).Trim();
            if (trimmed.Length > 0)
                return trimmed;
        }

        Version? assemblyVersion = assembly.GetName().Version;
        return assemblyVersion is not null ? assemblyVersion.ToString(3) : "unknown";
    }

    private static bool TryReadVersionFile(string directory, out string? version)
    {
        string path = Path.Combine(directory, VersionFileName);
        if (File.Exists(path))
        {
            string content = File.ReadAllText(path).Trim();
            if (content.Length > 0)
            {
                version = content;
                return true;
            }
        }

        version = null;
        return false;
    }
}
