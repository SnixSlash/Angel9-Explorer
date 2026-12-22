namespace Angel9.App;

/// <summary>How the UI writes sizes and offsets.</summary>
internal static class Format
{
    private static readonly string[] Units = ["bytes", "KiB", "MiB", "GiB", "TiB"];

    public static string Size(long bytes)
    {
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes:N0} bytes" : $"{value:0.##} {Units[unit]}";
    }

    public static string SizeWithBytes(long bytes) =>
        bytes < 1024 ? Size(bytes) : $"{Size(bytes)} ({bytes:N0} bytes)";

    public static string Offset(long offset) => $"0x{offset:X}";
}
