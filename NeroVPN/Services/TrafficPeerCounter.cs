using System.Threading;

namespace NeroVPN.Services;

internal sealed class TrafficPeerCounter
{
    private long _downloadBytes;
    private long _uploadBytes;

    public long DownloadBytes => Interlocked.Read(ref _downloadBytes);
    public long UploadBytes => Interlocked.Read(ref _uploadBytes);

    public void AddDownload(long bytes)
    {
        Interlocked.Add(ref _downloadBytes, bytes);
    }

    public void AddUpload(long bytes)
    {
        Interlocked.Add(ref _uploadBytes, bytes);
    }
}
