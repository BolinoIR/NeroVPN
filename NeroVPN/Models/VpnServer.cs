using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace NeroVPN.Models;

public sealed class VpnServer : INotifyPropertyChanged
{
    private int? _pingMs;
    private string _pingStatus = "Not pinged";
    private bool _isPinging;

    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Source { get; init; } = "";
    public string Group { get; init; } = "";
    public string Name { get; init; } = "";
    public string Country { get; init; } = "";
    public string City { get; init; } = "";
    public string Code { get; init; } = "";
    public string Endpoint { get; init; } = "";
    public int? Port { get; init; }
    public string Protocol { get; init; } = "";
    public string Payload { get; init; } = "";
    public bool IsConnectableCandidate { get; init; }

    public int? PingMs
    {
        get => _pingMs;
        set
        {
            if (_pingMs == value)
            {
                return;
            }

            _pingMs = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PingText));
            OnPropertyChanged(nameof(PingBrush));
        }
    }

    public string PingStatus
    {
        get => _pingStatus;
        set
        {
            if (_pingStatus == value)
            {
                return;
            }

            _pingStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PingText));
            OnPropertyChanged(nameof(PingBrush));
        }
    }

    public bool IsPinging
    {
        get => _isPinging;
        set
        {
            if (_isPinging == value)
            {
                return;
            }

            _isPinging = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PingText));
            OnPropertyChanged(nameof(PingBrush));
        }
    }

    public string Location
    {
        get
        {
            if (string.IsNullOrWhiteSpace(City))
            {
                return Country;
            }

            if (string.IsNullOrWhiteSpace(Country))
            {
                return City;
            }

            return $"{City}, {Country}";
        }
    }

    public string EndpointDisplay
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Endpoint))
            {
                return "metadata only";
            }

            return Port is > 0 ? $"{Endpoint}:{Port}" : Endpoint;
        }
    }

    public string ProtectedEndpointDisplay => string.IsNullOrWhiteSpace(Endpoint)
        ? "metadata only"
        : "hidden";

    public string PingText
    {
        get
        {
            if (IsPinging)
            {
                return "Pinging...";
            }

            return PingMs is > 0 ? $"{PingMs} ms" : PingStatus;
        }
    }

    public Brush PingBrush
    {
        get
        {
            if (IsPinging)
            {
                return Brushes.DeepSkyBlue;
            }

            if (PingMs is > 0 and <= 90)
            {
                return Brushes.LimeGreen;
            }

            if (PingMs is > 90 and <= 180)
            {
                return Brushes.Gold;
            }

            if (PingMs is > 180)
            {
                return Brushes.OrangeRed;
            }

            return PingStatus.Equals("Unreachable", StringComparison.OrdinalIgnoreCase)
                ? Brushes.IndianRed
                : Brushes.LightSlateGray;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
