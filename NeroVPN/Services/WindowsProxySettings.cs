using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace NeroVPN.Services;

public sealed class WindowsProxySettings : IDisposable
{
    private const string InternetSettingsPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private readonly RegistryValueSnapshot _proxyEnable;
    private readonly RegistryValueSnapshot _proxyServer;
    private readonly RegistryValueSnapshot _proxyOverride;
    private bool _disposed;

    private WindowsProxySettings(
        RegistryValueSnapshot proxyEnable,
        RegistryValueSnapshot proxyServer,
        RegistryValueSnapshot proxyOverride)
    {
        _proxyEnable = proxyEnable;
        _proxyServer = proxyServer;
        _proxyOverride = proxyOverride;
    }

    public static WindowsProxySettings Apply(int localPort)
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsPath, writable: true)
            ?? throw new InvalidOperationException("Could not open Windows internet settings registry key.");

        var settings = new WindowsProxySettings(
            RegistryValueSnapshot.Read(key, "ProxyEnable"),
            RegistryValueSnapshot.Read(key, "ProxyServer"),
            RegistryValueSnapshot.Read(key, "ProxyOverride"));

        key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
        key.SetValue("ProxyServer", $"http=127.0.0.1:{localPort};https=127.0.0.1:{localPort}", RegistryValueKind.String);
        key.SetValue("ProxyOverride", "<local>", RegistryValueKind.String);
        RefreshInternetOptions();

        return settings;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsPath, writable: true);
        if (key is null)
        {
            return;
        }

        _proxyEnable.Restore(key, "ProxyEnable");
        _proxyServer.Restore(key, "ProxyServer");
        _proxyOverride.Restore(key, "ProxyOverride");
        RefreshInternetOptions();
    }

    private static void RefreshInternetOptions()
    {
        InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
    }

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(
        IntPtr internet,
        int option,
        IntPtr buffer,
        int bufferLength);

    private readonly record struct RegistryValueSnapshot(bool Exists, object? Value, RegistryValueKind Kind)
    {
        public static RegistryValueSnapshot Read(RegistryKey key, string name)
        {
            var value = key.GetValue(name);
            if (value is null)
            {
                return new(false, null, RegistryValueKind.Unknown);
            }

            return new(true, value, key.GetValueKind(name));
        }

        public void Restore(RegistryKey key, string name)
        {
            if (!Exists)
            {
                key.DeleteValue(name, throwOnMissingValue: false);
                return;
            }

            key.SetValue(name, Value ?? "", Kind);
        }
    }
}
