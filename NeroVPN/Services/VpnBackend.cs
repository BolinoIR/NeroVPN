using NeroVPN.Models;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace NeroVPN.Services;

public sealed record VpnBackendResult(bool IsConnected, string Message);

public sealed class VpnBackend
{
    private readonly ServerCatalog _catalog = new();
    private LocalProxyTunnel? _proxyTunnel;
    private Tun2SocksTunnel? _adapterTunnel;
    private WindowsProxySettings? _proxySettings;

    public VpnBackendResult CurrentState { get; private set; } =
        new(false, "Windows tunnel backend is not attached yet.");

    public async Task<VpnBackendResult> ConnectAsync(VpnServer server, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await DisconnectAsync();

        var transport = await ResolveTransportAsync(server, cancellationToken);
        if (transport is null)
        {
            CurrentState = new(false, $"No live Windows transport is available for {server.Source} {server.Name}.");
            return CurrentState;
        }

        try
        {
            var tunProxyUri = transport.Value.ProxyUri;

            if (transport.Value.UseTls)
            {
                _proxyTunnel = LocalProxyTunnel.Start(
                    transport.Value.Host,
                    transport.Value.Port,
                    transport.Value.UseTls,
                    transport.Value.Username,
                    transport.Value.Password);

                tunProxyUri = $"http://127.0.0.1:{_proxyTunnel.LocalPort}";
            }

            try
            {
                _adapterTunnel = await Tun2SocksTunnel.StartAsync(
                    tunProxyUri,
                    transport.Value.Host,
                    cancellationToken);

                CurrentState = new(
                    true,
                    BuildConnectedMessage(server, transport.Value, "Windows adapter mode"));
                return CurrentState;
            }
            catch (Exception adapterException)
            {
                _adapterTunnel = null;

                _proxyTunnel ??= LocalProxyTunnel.Start(
                        transport.Value.Host,
                        transport.Value.Port,
                        transport.Value.UseTls,
                        transport.Value.Username,
                        transport.Value.Password);

                _proxySettings = WindowsProxySettings.Apply(_proxyTunnel.LocalPort);

                CurrentState = new(
                    true,
                    $"{BuildConnectedMessage(server, transport.Value, "Windows proxy fallback")}. TUN failed: {SanitizeAdapterError(adapterException.Message)}");
                return CurrentState;
            }

        }
        catch
        {
            if (_adapterTunnel is not null)
            {
                await _adapterTunnel.DisposeAsync();
                _adapterTunnel = null;
            }

            if (_proxyTunnel is not null)
            {
                await _proxyTunnel.DisposeAsync();
                _proxyTunnel = null;
            }

            _proxySettings?.Dispose();
            _proxySettings = null;

            CurrentState = new(false, "Could not attach the Windows backend for this route.");
            return CurrentState;
        }
    }

    public async Task<VpnBackendResult> DisconnectAsync()
    {
        _proxySettings?.Dispose();
        _proxySettings = null;

        if (_adapterTunnel is not null)
        {
            await _adapterTunnel.DisposeAsync();
            _adapterTunnel = null;
        }

        if (_proxyTunnel is not null)
        {
            await _proxyTunnel.DisposeAsync();
            _proxyTunnel = null;
        }

        CurrentState = new(false, "Disconnected.");
        return CurrentState;
    }

    public TrafficSnapshot GetTrafficSnapshot()
    {
        return _adapterTunnel?.GetSnapshot() ??
            _proxyTunnel?.GetSnapshot() ??
            new TrafficSnapshot(0, 0, 0, 0, []);
    }

    public async Task<string> GetPublicIpAsync(CancellationToken cancellationToken = default)
    {
        if (_adapterTunnel is not null)
        {
            using var directClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(8)
            };

            try
            {
                var ip = await directClient.GetStringAsync("https://api.ipify.org", cancellationToken);
                return string.IsNullOrWhiteSpace(ip) ? "Unknown" : ip.Trim();
            }
            catch
            {
                return "Checking failed";
            }
        }

        if (_proxyTunnel is null)
        {
            return "Disconnected";
        }

        using var handler = new HttpClientHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{_proxyTunnel.LocalPort}"),
            UseProxy = true
        };

        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(8)
        };

        try
        {
            var ip = await client.GetStringAsync("https://api.ipify.org", cancellationToken);
            return string.IsNullOrWhiteSpace(ip) ? "Unknown" : ip.Trim();
        }
        catch
        {
            return "Checking failed";
        }
    }

    private async Task<ProxyTransport?> ResolveTransportAsync(VpnServer selectedServer, CancellationToken cancellationToken)
    {
        if (TryReadProxyTransport(selectedServer, out var selectedTransport) &&
            await VerifyTransportAsync(selectedTransport, cancellationToken))
        {
            return selectedTransport;
        }

        IReadOnlyList<VpnServer> servers;
        try
        {
            servers = await _catalog.LoadAsync(cancellationToken);
        }
        catch
        {
            servers = [];
        }

        foreach (var server in servers
            .Where(server => server.Source.Equals(selectedServer.Source, StringComparison.OrdinalIgnoreCase))
            .Where(server => server.IsConnectableCandidate)
            .OrderByDescending(IsTlsProxyServer))
        {
            if (TryReadProxyTransport(server, out var transport) &&
                await VerifyTransportAsync(transport, cancellationToken))
            {
                return transport;
            }
        }

        foreach (var server in servers
            .Where(server => server.IsConnectableCandidate)
            .OrderByDescending(IsTlsProxyServer))
        {
            if (TryReadProxyTransport(server, out var transport) &&
                await VerifyTransportAsync(transport, cancellationToken))
            {
                return transport;
            }
        }

        return null;
    }

    private static bool IsTlsProxyServer(VpnServer server)
    {
        return server.Protocol.Contains("https", StringComparison.OrdinalIgnoreCase) ||
            server.Payload.Contains("\"protocol\":\"https\"", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> VerifyTransportAsync(ProxyTransport transport, CancellationToken cancellationToken)
    {
        try
        {
            await LocalProxyTunnel.VerifyUpstreamAsync(
                transport.Host,
                transport.Port,
                transport.UseTls,
                transport.Username,
                transport.Password,
                cancellationToken);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadProxyTransport(VpnServer server, out ProxyTransport transport)
    {
        transport = default;

        if (string.IsNullOrWhiteSpace(server.Endpoint) ||
            server.Port is not > 0 ||
            string.IsNullOrWhiteSpace(server.Payload))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(server.Payload);
            var root = document.RootElement;
            var username = ReadString(root, "username");
            var password = ReadString(root, "password");

            if (server.Source.Equals("VeePN", StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password)))
            {
                return false;
            }

            var protocol = ReadString(root, "protocol");
            var useTls = protocol.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                server.Protocol.Contains("https", StringComparison.OrdinalIgnoreCase);

            var proxyUri = BuildProxyUri(
                server.Endpoint,
                server.Port.Value,
                useTls,
                username,
                password);

            transport = new ProxyTransport(server.Endpoint, server.Port.Value, username, password, protocol, useTls, proxyUri);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildProxyUri(string host, int port, bool useTls, string username, string password)
    {
        var scheme = useTls ? "https" : "http";
        var credentials = string.IsNullOrWhiteSpace(username) && string.IsNullOrWhiteSpace(password)
            ? ""
            : $"{Uri.EscapeDataString(username)}:{Uri.EscapeDataString(password)}@";

        return $"{scheme}://{credentials}{host}:{port}";
    }

    private static string SanitizeAdapterError(string message)
    {
        return string.IsNullOrWhiteSpace(message)
            ? "adapter startup failed"
            : message.Replace("\r", " ").Replace("\n", " ").Trim();
    }

    private static string BuildConnectedMessage(VpnServer selectedServer, ProxyTransport transport, string mode)
    {
        var selectedLabel = $"{selectedServer.Source} {selectedServer.Name}";

        return $"Connected {selectedLabel} with NeroVPN {mode}";
    }

    private static string ReadString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? ""
            : "";
    }

    private readonly record struct ProxyTransport(
        string Host,
        int Port,
        string Username,
        string Password,
        string Protocol,
        bool UseTls,
        string ProxyUri);
}
