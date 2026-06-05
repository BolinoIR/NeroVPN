namespace NeroVPN.Models;

public sealed class TrafficPeerRow
{
    public string Address { get; init; } = "";
    public string Download { get; init; } = "";
    public string Upload { get; init; } = "";
    public string Total { get; init; } = "";
}
