using System.Security;
using Microsoft.Win32;

namespace Treemap.Host.WinForms;

/// <summary>
/// Remembers the number of scan threads per user, in the registry. A setting that cannot
/// be read or written is not worth interrupting anyone for, so failures are ignored.
/// </summary>
internal static class ScanThreadsSetting
{
    internal const string DefaultKey = @"Software\Treemap";

    private const string ValueName = "ScanThreads";

    /// <summary>The saved value, or null when there is none. The caller checks its range.</summary>
    internal static int? Load() => Load(DefaultKey);

    internal static void Save(int threads) => Save(threads, DefaultKey);

    internal static int? Load(string keyPath)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(keyPath);
            return key?.GetValue(ValueName) as int?;
        }
        catch (Exception exception) when (exception is IOException or SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static void Save(int threads, string keyPath)
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(keyPath);
            key.SetValue(ValueName, threads, RegistryValueKind.DWord);
        }
        catch (Exception exception) when (exception is IOException or SecurityException or UnauthorizedAccessException)
        {
        }
    }
}
