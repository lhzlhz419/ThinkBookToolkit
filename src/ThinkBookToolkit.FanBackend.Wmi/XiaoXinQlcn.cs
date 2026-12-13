using System;
using Microsoft.Win32;

namespace ThinkBookToolkit;

// Shared by the settings loader and the independently loaded WMI backend.
internal static class XiaoXinQlcn
{
    internal const int DefaultMaximumRpm = 6700;
    internal static bool IsCurrent { get; } = Detect();

    private static bool Detect()
    {
        try
        {
            using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            return Matches(bios?.GetValue("BIOSVersion") as string,
                bios?.GetValue("SystemProductName") as string,
                bios?.GetValue("SystemFamily") as string);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            return false;
        }
    }

    internal static bool Matches(string? version, string? product, string? family)
    {
        static bool Model(string? value) =>
            value?.Contains("XiaoXinPro 14 IAH10", StringComparison.OrdinalIgnoreCase) == true ||
            value?.Contains("XiaoXinPro 14 IAX10", StringComparison.OrdinalIgnoreCase) == true;
        return version?.StartsWith("QLCN", StringComparison.OrdinalIgnoreCase) == true &&
            (product?.StartsWith("83JK", StringComparison.OrdinalIgnoreCase) == true ||
             Model(family) || Model(product));
    }
}
