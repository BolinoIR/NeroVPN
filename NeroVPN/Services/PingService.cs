using System.Net.NetworkInformation;
using NeroVPN.Models;

namespace NeroVPN.Services;

public sealed class PingService
{
    public async Task PingAsync(VpnServer server, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(server.Endpoint))
        {
            server.PingMs = null;
            server.PingStatus = "No endpoint";
            return;
        }

        var host = NormalizeHost(server.Endpoint);
        server.IsPinging = true;
        server.PingMs = null;
        server.PingStatus = "Pinging";

        try
        {
            using var ping = new Ping();
            var replyTask = ping.SendPingAsync(host, 2500);
            var reply = await replyTask.WaitAsync(cancellationToken);

            if (reply.Status == IPStatus.Success)
            {
                server.PingMs = (int)Math.Max(1, reply.RoundtripTime);
                server.PingStatus = "Online";
            }
            else
            {
                server.PingMs = null;
                server.PingStatus = reply.Status.ToString();
            }
        }
        catch (OperationCanceledException)
        {
            server.PingMs = null;
            server.PingStatus = "Canceled";
        }
        catch
        {
            server.PingMs = null;
            server.PingStatus = "Unreachable";
        }
        finally
        {
            server.IsPinging = false;
        }
    }

    private static string NormalizeHost(string endpoint)
    {
        var value = endpoint.Trim();

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host;
        }

        var slashIndex = value.IndexOf('/');
        if (slashIndex >= 0)
        {
            value = value[..slashIndex];
        }

        var colonIndex = value.IndexOf(':');
        if (colonIndex > 0)
        {
            value = value[..colonIndex];
        }

        return value;
    }
}
