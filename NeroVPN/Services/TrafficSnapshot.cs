namespace NeroVPN.Services;

public sealed record TrafficSnapshot(
    long DownloadBytes,
    long UploadBytes,
    long DownloadBytesPerSecond,
    long UploadBytesPerSecond,
    IReadOnlyList<TrafficPeerSnapshot> Peers);

public sealed record TrafficPeerSnapshot(
    string Address,
    long DownloadBytes,
    long UploadBytes);
