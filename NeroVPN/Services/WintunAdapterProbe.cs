using System.IO;

namespace NeroVPN.Services;

public static class WintunAdapterProbe
{
    public static string GetStatusText()
    {
        var wintunOutputPath = Path.Combine(AppContext.BaseDirectory, "wintun.dll");
        var wintunProjectPath = Path.Combine(AppContext.BaseDirectory, "Native", "wintun.dll");
        var tun2SocksOutputPath = Path.Combine(AppContext.BaseDirectory, "tun2socks.exe");
        var tun2SocksProjectPath = Path.Combine(AppContext.BaseDirectory, "Tools", "tun2socks.exe");

        var hasWintun = File.Exists(wintunOutputPath) || File.Exists(wintunProjectPath);
        var hasTun2Socks = File.Exists(tun2SocksOutputPath) || File.Exists(tun2SocksProjectPath);

        if (hasWintun && hasTun2Socks)
        {
            return Environment.Is64BitProcess
                ? "Adapter stack ready"
                : "Adapter copied, x64 build recommended";
        }

        return hasWintun ? "tun2socks missing" : "Wintun missing";
    }
}
