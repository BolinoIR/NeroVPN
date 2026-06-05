using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.IO;
using System.Collections.Concurrent;
using System.Threading;

namespace NeroVPN.Services;

public sealed class LocalProxyTunnel : IAsyncDisposable
{
    private const int MaxHeaderBytes = 64 * 1024;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly string _upstreamHost;
    private readonly int _upstreamPort;
    private readonly bool _upstreamUsesTls;
    private readonly string _authorizationHeader;
    private readonly Task _acceptLoop;
    private readonly ConcurrentDictionary<string, TrafficPeerCounter> _peers = new(StringComparer.OrdinalIgnoreCase);
    private long _downloadBytes;
    private long _uploadBytes;
    private long _lastSnapshotDownloadBytes;
    private long _lastSnapshotUploadBytes;
    private long _lastSnapshotTicks = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private LocalProxyTunnel(
        TcpListener listener,
        string upstreamHost,
        int upstreamPort,
        bool upstreamUsesTls,
        string username,
        string password)
    {
        _listener = listener;
        _upstreamHost = upstreamHost;
        _upstreamPort = upstreamPort;
        _upstreamUsesTls = upstreamUsesTls;
        _authorizationHeader = BuildAuthorizationHeader(username, password);
        LocalPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    public int LocalPort { get; }

    public TrafficSnapshot GetSnapshot()
    {
        var nowTicks = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var downloadBytes = Interlocked.Read(ref _downloadBytes);
        var uploadBytes = Interlocked.Read(ref _uploadBytes);
        var elapsedMs = Math.Max(1, nowTicks - Interlocked.Exchange(ref _lastSnapshotTicks, nowTicks));
        var previousDownload = Interlocked.Exchange(ref _lastSnapshotDownloadBytes, downloadBytes);
        var previousUpload = Interlocked.Exchange(ref _lastSnapshotUploadBytes, uploadBytes);

        return new TrafficSnapshot(
            downloadBytes,
            uploadBytes,
            (downloadBytes - previousDownload) * 1000 / elapsedMs,
            (uploadBytes - previousUpload) * 1000 / elapsedMs,
            _peers
                .Select(peer => new TrafficPeerSnapshot(peer.Key, peer.Value.DownloadBytes, peer.Value.UploadBytes))
                .OrderByDescending(peer => peer.DownloadBytes + peer.UploadBytes)
                .Take(300)
                .ToList());
    }

    public static LocalProxyTunnel Start(
        string upstreamHost,
        int upstreamPort,
        bool upstreamUsesTls,
        string username,
        string password)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new LocalProxyTunnel(listener, upstreamHost, upstreamPort, upstreamUsesTls, username, password);
    }

    public static async Task VerifyUpstreamAsync(
        string upstreamHost,
        int upstreamPort,
        bool upstreamUsesTls,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));

        using var upstream = new TcpClient();
        SslStream? tlsStream = null;

        await upstream.ConnectAsync(upstreamHost, upstreamPort, timeout.Token);
        Stream upstreamStream = upstream.GetStream();

        if (upstreamUsesTls)
        {
            tlsStream = new SslStream(upstreamStream, leaveInnerStreamOpen: false);
            await tlsStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = upstreamHost,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck
            }, timeout.Token);
            upstreamStream = tlsStream;
        }

        try
        {
            var auth = BuildAuthorizationHeader(username, password);
            var request = Encoding.ASCII.GetBytes(
                "CONNECT www.cloudflare.com:443 HTTP/1.1\r\n" +
                "Host: www.cloudflare.com:443\r\n" +
                auth +
                "Proxy-Connection: keep-alive\r\n\r\n");

            await upstreamStream.WriteAsync(request, timeout.Token);

            var response = await ReadInitialRequestAsync(upstreamStream, timeout.Token);
            var headerText = Encoding.ASCII.GetString(response.Header);

            if (!headerText.StartsWith("HTTP/1.1 2", StringComparison.OrdinalIgnoreCase) &&
                !headerText.StartsWith("HTTP/1.0 2", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The selected proxy did not accept a CONNECT request.");
            }
        }
        finally
        {
            tlsStream?.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        _listener.Stop();

        try
        {
            await _acceptLoop;
        }
        catch
        {
            // The listener is intentionally closed during shutdown.
        }

        _shutdown.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await _listener.AcceptTcpClientAsync(_shutdown.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, _shutdown.Token), _shutdown.Token);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using var clientConnection = client;
        using var upstream = new TcpClient();
        SslStream? tlsStream = null;

        try
        {
            await upstream.ConnectAsync(_upstreamHost, _upstreamPort, cancellationToken);

            var clientStream = clientConnection.GetStream();
            Stream upstreamStream = upstream.GetStream();

            if (_upstreamUsesTls)
            {
                tlsStream = new SslStream(upstreamStream, leaveInnerStreamOpen: false);
                await tlsStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = _upstreamHost,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck
                }, cancellationToken);
                upstreamStream = tlsStream;
            }

            var request = await ReadInitialRequestAsync(clientStream, cancellationToken);

            if (request.Header.Length == 0)
            {
                return;
            }

            var target = ParseTarget(request.Header);
            var peer = _peers.GetOrAdd(target, _ => new TrafficPeerCounter());
            var authorizedHeader = AddProxyAuthorization(request.Header);
            await upstreamStream.WriteAsync(authorizedHeader, cancellationToken);
            AddUpload(peer, authorizedHeader.Length);

            if (request.Remainder.Length > 0)
            {
                await upstreamStream.WriteAsync(request.Remainder, cancellationToken);
                AddUpload(peer, request.Remainder.Length);
            }

            var clientToUpstream = RelayAsync(clientStream, upstreamStream, bytes => AddUpload(peer, bytes), cancellationToken);
            var upstreamToClient = RelayAsync(upstreamStream, clientStream, bytes => AddDownload(peer, bytes), cancellationToken);
            await Task.WhenAny(clientToUpstream, upstreamToClient);
        }
        catch
        {
            // Drop failed proxy sessions. Browsers will retry naturally.
        }
        finally
        {
            tlsStream?.Dispose();
        }
    }

    private static async Task<(byte[] Header, byte[] Remainder)> ReadInitialRequestAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        var data = new List<byte>(8192);

        while (data.Count < MaxHeaderBytes)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            data.AddRange(buffer.AsSpan(0, read).ToArray());
            var headerEnd = FindHeaderEnd(data);

            if (headerEnd >= 0)
            {
                var split = headerEnd + 4;
                return ([.. data.Take(split)], [.. data.Skip(split)]);
            }
        }

        return ([], []);
    }

    private byte[] AddProxyAuthorization(byte[] requestHeader)
    {
        var headerText = Encoding.ASCII.GetString(requestHeader);

        if (headerText.Contains("\r\nProxy-Authorization:", StringComparison.OrdinalIgnoreCase))
        {
            return requestHeader;
        }

        var firstLineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
        if (firstLineEnd < 0)
        {
            return requestHeader;
        }

        var modified = headerText.Insert(firstLineEnd + 2, _authorizationHeader);
        return Encoding.ASCII.GetBytes(modified);
    }

    private async Task RelayAsync(
        Stream source,
        Stream destination,
        Action<int> recordBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];

        while (!cancellationToken.IsCancellationRequested)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            recordBytes(read);
        }
    }

    private void AddDownload(TrafficPeerCounter peer, int bytes)
    {
        Interlocked.Add(ref _downloadBytes, bytes);
        peer.AddDownload(bytes);
    }

    private void AddUpload(TrafficPeerCounter peer, int bytes)
    {
        Interlocked.Add(ref _uploadBytes, bytes);
        peer.AddUpload(bytes);
    }

    private static string ParseTarget(byte[] requestHeader)
    {
        var headerText = Encoding.ASCII.GetString(requestHeader);
        var firstLineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
        var firstLine = firstLineEnd >= 0 ? headerText[..firstLineEnd] : headerText;
        var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length >= 2)
        {
            if (parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                return NormalizeTarget(parts[1]);
            }

            if (Uri.TryCreate(parts[1], UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
            }
        }

        foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
            {
                return NormalizeTarget(line[5..].Trim());
            }
        }

        return "unknown";
    }

    private static string NormalizeTarget(string target)
    {
        var value = target.Trim();
        return string.IsNullOrWhiteSpace(value) ? "unknown" : value;
    }

    private static int FindHeaderEnd(List<byte> data)
    {
        for (var index = 3; index < data.Count; index++)
        {
            if (data[index - 3] == '\r' &&
                data[index - 2] == '\n' &&
                data[index - 1] == '\r' &&
                data[index] == '\n')
            {
                return index - 3;
            }
        }

        return -1;
    }

    private static string BuildAuthorizationHeader(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username) && string.IsNullOrWhiteSpace(password))
        {
            return "";
        }

        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{username}:{password}"));
        return $"Proxy-Authorization: Basic {credentials}\r\n";
    }
}
