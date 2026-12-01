namespace WhiteListApi.Diagnostics;

using System.Globalization;

public readonly record struct ContainerMemoryUsage(long? CurrentBytes, long? LimitBytes)
{
    private const long UnlimitedCgroupLimitThreshold = 1L << 60;

    public static ContainerMemoryUsage Read()
    {
        long? current = ReadCgroupValue("/sys/fs/cgroup/memory.current")
            ?? ReadCgroupValue("/sys/fs/cgroup/memory/memory.usage_in_bytes");
        long? limit = ReadCgroupValue("/sys/fs/cgroup/memory.max")
            ?? ReadCgroupValue("/sys/fs/cgroup/memory/memory.limit_in_bytes");

        return new ContainerMemoryUsage(current, limit);
    }

    private static long? ReadCgroupValue(string path)
    {
        try
        {
            string value = File.ReadAllText(path).Trim();
            if (value.Equals("max", StringComparison.OrdinalIgnoreCase)
                || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long bytes)
                || bytes < 0
                || bytes > UnlimitedCgroupLimitThreshold)
            {
                return null;
            }

            return bytes;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
