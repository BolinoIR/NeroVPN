using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;

namespace NeroVPN.Services;

public sealed class Tun2SocksTunnel : IAsyncDisposable
{
    private const string PreferredInterfaceName = "NeroVPN";
    private const string WindowsDeviceName = "wintun";
    private const string TunAddress = "198.18.0.1";
    private readonly Process _process;
    private readonly string _interfaceId;
    private readonly string _interfaceName;
    private readonly List<IPAddress> _pinnedAddresses;
    private readonly HashSet<string> _hiddenPeerAddresses;
    private long _lastSnapshotDownloadBytes;
    private long _lastSnapshotUploadBytes;
    private long _lastSnapshotTicks = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private bool _disposed;

    private Tun2SocksTunnel(Process process, AdapterIdentity adapter, IEnumerable<IPAddress> pinnedAddresses)
    {
        _process = process;
        _interfaceId = adapter.Id;
        _interfaceName = adapter.Name;
        _pinnedAddresses = pinnedAddresses.ToList();
        _hiddenPeerAddresses = _pinnedAddresses.Select(address => address.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static async Task<Tun2SocksTunnel> StartAsync(
        string upstreamProxyUri,
        string upstreamHost,
        CancellationToken cancellationToken)
    {
        var executablePath = Path.Combine(AppContext.BaseDirectory, "tun2socks.exe");
        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException("tun2socks.exe was not found in the NeroVPN runtime folder.", executablePath);
        }

        var pinnedAddresses = (await Dns.GetHostAddressesAsync(upstreamHost, cancellationToken))
            .Where(address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            .Distinct()
            .ToList();

        if (pinnedAddresses.Count == 0)
        {
            throw new InvalidOperationException("Could not resolve the selected upstream transport before attaching the adapter.");
        }

        var defaultGateway = await GetDefaultGatewayAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(defaultGateway))
        {
            throw new InvalidOperationException("Could not find the current Windows default gateway.");
        }

        var dnsServers = (await GetSystemDnsServersAsync(cancellationToken)).ToList();
        if (dnsServers.Count == 0)
        {
            dnsServers.Add(IPAddress.Parse("1.1.1.1"));
            dnsServers.Add(IPAddress.Parse("8.8.8.8"));
        }

        pinnedAddresses.AddRange(dnsServers);
        pinnedAddresses = pinnedAddresses.Distinct().ToList();

        foreach (var address in pinnedAddresses)
        {
            await RunCommandAsync("route", $"delete {address}", ignoreFailures: true, cancellationToken);
            await RunCommandAsync("route", $"add {address} mask 255.255.255.255 {defaultGateway} metric 1", ignoreFailures: false, cancellationToken);
        }

        var logPath = Path.Combine(AppContext.BaseDirectory, "NeroVPN-tun2socks.log");
        await File.WriteAllTextAsync(logPath, $"NeroVPN adapter start {DateTimeOffset.Now:O}{Environment.NewLine}", cancellationToken);
        var existingInterfaceIds = NetworkInterface.GetAllNetworkInterfaces()
            .Select(adapter => adapter.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        startInfo.ArgumentList.Add("-device");
        startInfo.ArgumentList.Add(WindowsDeviceName);
        startInfo.ArgumentList.Add("-proxy");
        startInfo.ArgumentList.Add(upstreamProxyUri);
        startInfo.ArgumentList.Add("-mtu");
        startInfo.ArgumentList.Add("1500");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("info");

        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start tun2socks.");
        _ = DrainProcessPipeAsync(process.StandardOutput, logPath, cancellationToken);
        _ = DrainProcessPipeAsync(process.StandardError, logPath, cancellationToken);

        try
        {
            await Task.Delay(400, cancellationToken);
            if (process.HasExited)
            {
                throw new InvalidOperationException($"tun2socks exited before the adapter was ready. See {logPath}");
            }

            var adapter = await WaitForInterfaceAsync(existingInterfaceIds, cancellationToken);
            var interfaceIndex = await WaitForConfigurableInterfaceAsync(adapter, cancellationToken);
            await TryRenameInterfaceAsync(interfaceIndex, cancellationToken);

            var renamedAdapter = FindPreferredInterface();
            if (renamedAdapter is not null && renamedAdapter.Id.Equals(adapter.Id, StringComparison.OrdinalIgnoreCase))
            {
                adapter = new AdapterIdentity(renamedAdapter.Id, renamedAdapter.Name, renamedAdapter.Description);
            }

            await ConfigureInterfaceAsync(interfaceIndex, dnsServers, cancellationToken);

            return new Tun2SocksTunnel(process, adapter, pinnedAddresses);
        }
        catch
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await CleanupRoutesAsync(PreferredInterfaceName, pinnedAddresses, CancellationToken.None);
            await CleanupRoutesAsync(WindowsDeviceName, [], CancellationToken.None);
            throw;
        }
    }

    public TrafficSnapshot GetSnapshot()
    {
        var networkInterface = FindInterface(_interfaceId, _interfaceName);
        if (networkInterface is null)
        {
            return new TrafficSnapshot(0, 0, 0, 0, GetActivePeers());
        }

        var stats = networkInterface.GetIPv4Statistics();
        var nowTicks = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var downloadBytes = Math.Max(0, stats.BytesReceived);
        var uploadBytes = Math.Max(0, stats.BytesSent);
        var elapsedMs = Math.Max(1, nowTicks - Interlocked.Exchange(ref _lastSnapshotTicks, nowTicks));
        var previousDownload = Interlocked.Exchange(ref _lastSnapshotDownloadBytes, downloadBytes);
        var previousUpload = Interlocked.Exchange(ref _lastSnapshotUploadBytes, uploadBytes);

        return new TrafficSnapshot(
            downloadBytes,
            uploadBytes,
            Math.Max(0, downloadBytes - previousDownload) * 1000 / elapsedMs,
            Math.Max(0, uploadBytes - previousUpload) * 1000 / elapsedMs,
            GetActivePeers());
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        await CleanupRoutesAsync(_interfaceId, _interfaceName, _pinnedAddresses, CancellationToken.None);

        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }

        _process.Dispose();
    }

    private static async Task ConfigureInterfaceAsync(int interfaceIndex, IReadOnlyList<IPAddress> dnsServers, CancellationToken cancellationToken)
    {
        var dnsArray = dnsServers.Count == 0
            ? "@()"
            : "@(" + string.Join(",", dnsServers.Take(3).Select(address => $"'{address}'")) + ")";

        var command = new StringBuilder()
            .AppendLine("$ErrorActionPreference = 'Stop'")
            .AppendLine($"$ifIndex = {interfaceIndex}")
            .AppendLine("Set-NetIPInterface -InterfaceIndex $ifIndex -AddressFamily IPv4 -Dhcp Disabled -ErrorAction SilentlyContinue")
            .AppendLine("Get-NetIPAddress -InterfaceIndex $ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false -ErrorAction SilentlyContinue")
            .AppendLine($"New-NetIPAddress -InterfaceIndex $ifIndex -IPAddress '{TunAddress}' -PrefixLength 24 -Type Unicast -PolicyStore ActiveStore | Out-Null")
            .AppendLine($"$dnsServers = {dnsArray}")
            .AppendLine("if ($dnsServers.Count -gt 0) {")
            .AppendLine("    Set-DnsClientServerAddress -InterfaceIndex $ifIndex -ServerAddresses $dnsServers -ErrorAction SilentlyContinue")
            .AppendLine("}")
            .AppendLine("Get-NetRoute -InterfaceIndex $ifIndex -DestinationPrefix '0.0.0.0/1' -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false -ErrorAction SilentlyContinue")
            .AppendLine("Get-NetRoute -InterfaceIndex $ifIndex -DestinationPrefix '128.0.0.0/1' -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false -ErrorAction SilentlyContinue")
            .AppendLine("New-NetRoute -InterfaceIndex $ifIndex -DestinationPrefix '0.0.0.0/1' -NextHop '0.0.0.0' -RouteMetric 1 -PolicyStore ActiveStore | Out-Null")
            .AppendLine("New-NetRoute -InterfaceIndex $ifIndex -DestinationPrefix '128.0.0.0/1' -NextHop '0.0.0.0' -RouteMetric 1 -PolicyStore ActiveStore | Out-Null")
            .ToString();

        await RunPowerShellAsync(command, ignoreFailures: false, cancellationToken);
    }

    private static async Task CleanupRoutesAsync(string interfaceName, IEnumerable<IPAddress> pinnedAddresses, CancellationToken cancellationToken)
    {
        var escapedInterfaceName = EscapePowerShellSingleQuoted(interfaceName);
        var cleanupCommand = new StringBuilder()
            .AppendLine($"$adapter = Get-NetAdapter -Name '{escapedInterfaceName}' -ErrorAction SilentlyContinue")
            .AppendLine("if ($adapter) {")
            .AppendLine("    Get-NetRoute -InterfaceIndex $adapter.ifIndex -DestinationPrefix '0.0.0.0/1' -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false -ErrorAction SilentlyContinue")
            .AppendLine("    Get-NetRoute -InterfaceIndex $adapter.ifIndex -DestinationPrefix '128.0.0.0/1' -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false -ErrorAction SilentlyContinue")
            .AppendLine($"    Get-NetIPAddress -InterfaceIndex $adapter.ifIndex -IPAddress '{TunAddress}' -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false -ErrorAction SilentlyContinue")
            .AppendLine("    Set-DnsClientServerAddress -InterfaceIndex $adapter.ifIndex -ResetServerAddresses -ErrorAction SilentlyContinue")
            .AppendLine("}")
            .ToString();

        await RunPowerShellAsync(cleanupCommand, ignoreFailures: true, cancellationToken);

        foreach (var address in pinnedAddresses)
        {
            await RunCommandAsync("route", $"delete {address}", ignoreFailures: true, cancellationToken);
        }
    }

    private static async Task CleanupRoutesAsync(
        string interfaceId,
        string interfaceName,
        IEnumerable<IPAddress> pinnedAddresses,
        CancellationToken cancellationToken)
    {
        var interfaceIndex = await TryFindAdapterIndexAsync(new AdapterIdentity(interfaceId, interfaceName, ""), cancellationToken);
        if (interfaceIndex is > 0)
        {
            var cleanupCommand = new StringBuilder()
                .AppendLine($"$ifIndex = {interfaceIndex.Value}")
                .AppendLine("Get-NetRoute -InterfaceIndex $ifIndex -DestinationPrefix '0.0.0.0/1' -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false -ErrorAction SilentlyContinue")
                .AppendLine("Get-NetRoute -InterfaceIndex $ifIndex -DestinationPrefix '128.0.0.0/1' -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false -ErrorAction SilentlyContinue")
                .AppendLine($"Get-NetIPAddress -InterfaceIndex $ifIndex -IPAddress '{TunAddress}' -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false -ErrorAction SilentlyContinue")
                .AppendLine("Set-DnsClientServerAddress -InterfaceIndex $ifIndex -ResetServerAddresses -ErrorAction SilentlyContinue")
                .ToString();

            await RunPowerShellAsync(cleanupCommand, ignoreFailures: true, cancellationToken);
        }

        foreach (var address in pinnedAddresses)
        {
            await RunCommandAsync("route", $"delete {address}", ignoreFailures: true, cancellationToken);
        }
    }

    private IReadOnlyList<TrafficPeerSnapshot> GetActivePeers()
    {
        try
        {
            return IPGlobalProperties
                .GetIPGlobalProperties()
                .GetActiveTcpConnections()
                .Where(connection => connection.State == TcpState.Established)
                .Select(connection => connection.RemoteEndPoint)
                .Where(endpoint => endpoint.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                .Where(endpoint => !IPAddress.IsLoopback(endpoint.Address))
                .Where(endpoint => !_hiddenPeerAddresses.Contains(endpoint.Address.ToString()))
                .GroupBy(endpoint => endpoint.ToString(), StringComparer.OrdinalIgnoreCase)
                .Select(group => new TrafficPeerSnapshot(group.Key, 0, 0))
                .OrderBy(peer => peer.Address)
                .Take(300)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static NetworkInterface? FindInterface(string interfaceId, string interfaceName)
    {
        var adapters = NetworkInterface.GetAllNetworkInterfaces();
        return adapters.FirstOrDefault(adapter => adapter.Id.Equals(interfaceId, StringComparison.OrdinalIgnoreCase)) ??
            adapters.FirstOrDefault(adapter => adapter.Name.Equals(interfaceName, StringComparison.OrdinalIgnoreCase));
    }

    private static NetworkInterface? FindPreferredInterface()
    {
        return NetworkInterface
            .GetAllNetworkInterfaces()
            .FirstOrDefault(IsNeroVpnInterface);
    }

    private static async Task<AdapterIdentity> WaitForInterfaceAsync(
        HashSet<string> existingInterfaceIds,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var adapters = NetworkInterface.GetAllNetworkInterfaces();
            var adapter = adapters.FirstOrDefault(adapter => !existingInterfaceIds.Contains(adapter.Id) && IsWintunInterface(adapter)) ??
                adapters.FirstOrDefault(IsNeroVpnInterface) ??
                adapters.FirstOrDefault(adapter => adapter.Name.Equals(WindowsDeviceName, StringComparison.OrdinalIgnoreCase));

            if (adapter is not null)
            {
                return new AdapterIdentity(adapter.Id, adapter.Name, adapter.Description);
            }

            await Task.Delay(250, cancellationToken);
        }

        throw new InvalidOperationException("The Windows Wintun adapter did not appear in time.");
    }

    private static bool IsNeroVpnInterface(NetworkInterface adapter)
    {
        return adapter.Name.Equals(PreferredInterfaceName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWintunInterface(NetworkInterface adapter)
    {
        return adapter.Name.Contains("wintun", StringComparison.OrdinalIgnoreCase) ||
            adapter.Description.Contains("wintun", StringComparison.OrdinalIgnoreCase) ||
            adapter.Description.Contains("tun2socks", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task TryRenameInterfaceAsync(int interfaceIndex, CancellationToken cancellationToken)
    {
        await RunPowerShellAsync(
            $"Rename-NetAdapter -InterfaceIndex {interfaceIndex} -NewName '{PreferredInterfaceName}' -ErrorAction SilentlyContinue",
            ignoreFailures: true,
            cancellationToken);
    }

    private static async Task<int> WaitForConfigurableInterfaceAsync(AdapterIdentity adapter, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 80; attempt++)
        {
            var interfaceIndex = await TryFindAdapterIndexAsync(adapter, cancellationToken);
            if (interfaceIndex is > 0)
            {
                return interfaceIndex.Value;
            }

            await Task.Delay(250, cancellationToken);
        }

        var adapters = await RunPowerShellAsync(
            "Get-NetAdapter -IncludeHidden | Select-Object ifIndex,Name,InterfaceGuid,InterfaceDescription,Status | ConvertTo-Json -Compress",
            ignoreFailures: true,
            CancellationToken.None);

        throw new InvalidOperationException($"The Windows adapter '{adapter.Name}' appeared but was not configurable by GUID/index in time. Adapters: {adapters}");
    }

    private static async Task<int?> TryFindAdapterIndexAsync(AdapterIdentity adapter, CancellationToken cancellationToken)
    {
        var escapedName = EscapePowerShellSingleQuoted(adapter.Name);
        var escapedId = EscapePowerShellSingleQuoted(adapter.Id);
        var command = new StringBuilder()
            .AppendLine($"$id = '{escapedId}'")
            .AppendLine($"$name = '{escapedName}'")
            .AppendLine("$adapter = Get-NetAdapter -IncludeHidden -ErrorAction SilentlyContinue | Where-Object { $_.InterfaceGuid -eq $id -or $_.DeviceID -eq $id -or $_.Name -eq $name } | Select-Object -First 1")
            .AppendLine("if ($adapter -and $adapter.ifIndex -gt 0) { $adapter.ifIndex }")
            .ToString();

        var output = await RunPowerShellAsync(command, ignoreFailures: true, cancellationToken);
        return int.TryParse(output.Trim(), out var interfaceIndex) && interfaceIndex > 0
            ? interfaceIndex
            : null;
    }

    private static async Task<string> GetDefaultGatewayAsync(CancellationToken cancellationToken)
    {
        return (await RunPowerShellAsync(
            "$r = Get-NetRoute -DestinationPrefix '0.0.0.0/0' | Where-Object { $_.NextHop -and $_.NextHop -ne '0.0.0.0' } | Sort-Object @{ Expression = { $_.RouteMetric + $_.InterfaceMetric } } | Select-Object -First 1; if ($r) { $r.NextHop }",
            ignoreFailures: false,
            cancellationToken)).Trim();
    }

    private static async Task<IReadOnlyList<IPAddress>> GetSystemDnsServersAsync(CancellationToken cancellationToken)
    {
        var output = await RunPowerShellAsync(
            "Get-DnsClientServerAddress -AddressFamily IPv4 | Where-Object { $_.ServerAddresses } | ForEach-Object { $_.ServerAddresses }",
            ignoreFailures: true,
            cancellationToken);

        return output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => IPAddress.TryParse(value, out var address) ? address : null)
            .Where(address => address is not null && !IPAddress.IsLoopback(address))
            .Cast<IPAddress>()
            .ToList();
    }

    private static Task<string> RunPowerShellAsync(
        string command,
        bool ignoreFailures,
        CancellationToken cancellationToken)
    {
        var encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        return RunCommandAsync(
            "powershell",
            $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encodedCommand}",
            ignoreFailures,
            cancellationToken);
    }

    private static string EscapePowerShellSingleQuoted(string value)
    {
        return value.Replace("'", "''", StringComparison.Ordinal);
    }

    private static async Task<string> RunCommandAsync(
        string fileName,
        string arguments,
        bool ignoreFailures,
        CancellationToken cancellationToken)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        }) ?? throw new InvalidOperationException($"Could not start {fileName}.");

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);

        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode != 0 && !ignoreFailures)
        {
            throw new InvalidOperationException($"{fileName} failed: {(string.IsNullOrWhiteSpace(error) ? output : error).Trim()}");
        }

        return output;
    }

    private static async Task DrainProcessPipeAsync(StreamReader reader, string logPath, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellationToken);
                if (line is null)
                {
                    break;
                }

                await File.AppendAllTextAsync(logPath, line + Environment.NewLine, cancellationToken);
            }
        }
        catch
        {
            // Best effort diagnostic logging only.
        }
    }

    private readonly record struct AdapterIdentity(string Id, string Name, string Description);
}
