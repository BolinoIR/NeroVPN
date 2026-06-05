using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using NeroVPN.Models;
using NeroVPN.Services;

namespace NeroVPN;

public partial class MainWindow : Window
{
    private readonly ServerCatalog _catalog = new();
    private readonly PingService _pingService = new();
    private readonly VpnBackend _backend = new();
    private readonly ObservableCollection<VpnServer> _goFlyServers = [];
    private readonly ObservableCollection<VpnServer> _externalServers = [];
    private readonly ObservableCollection<TrafficPeerRow> _trafficPeers = [];
    private readonly DispatcherTimer _trafficTimer;
    private VpnServer? _selectedServer;
    private bool _isBusy;
    private bool _isConnected;

    public MainWindow()
    {
        InitializeComponent();
        GoFlyGrid.ItemsSource = _goFlyServers;
        ExternalGrid.ItemsSource = _externalServers;
        PeerGrid.ItemsSource = _trafficPeers;

        _trafficTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _trafficTimer.Tick += (_, _) => UpdateTrafficUi();
        _trafficTimer.Start();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        WintunText.Text = WintunAdapterProbe.GetStatusText();
        await LoadServersAsync();
        AnimateSplashExit();
    }

    private async Task LoadServersAsync()
    {
        SetBusy(true, "Loading servers");

        try
        {
            var servers = await _catalog.LoadAsync();

            _goFlyServers.Clear();
            _externalServers.Clear();

            foreach (var server in servers)
            {
                if (server.Group.Equals("GoFly", StringComparison.OrdinalIgnoreCase))
                {
                    _goFlyServers.Add(server);
                }
                else
                {
                    _externalServers.Add(server);
                }
            }

            CatalogSummaryText.Text =
                $"{_goFlyServers.Count} GoFly servers, {_externalServers.Count} external entries";

            SelectServer(_goFlyServers.FirstOrDefault() ?? _externalServers.FirstOrDefault());
            StatusText.Text = "Ready";
            UpdateConnectionUi();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Catalog error";
            BackendText.Text = $"Could not load catalog: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ServerGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is DataGrid grid && grid.SelectedItem is VpnServer server)
        {
            SelectServer(server);
        }
    }

    private void SelectServer(VpnServer? server)
    {
        _selectedServer = server;

        if (server is null)
        {
            SelectedNameText.Text = "None";
            SelectedDetailText.Text = "Choose a server to prepare NeroVPN.";
            EndpointText.Text = "Not selected";
            ProtocolText.Text = "Not selected";
            PingText.Text = "Not pinged";
            return;
        }

        SelectedNameText.Text = server.Name;
        SelectedDetailText.Text = $"{server.Source} - {server.Location}";
        EndpointText.Text = server.ProtectedEndpointDisplay;
        ProtocolText.Text = server.Protocol;
        PingText.Text = server.PingText;
        PingText.Foreground = server.PingBrush;

        server.PropertyChanged -= SelectedServer_PropertyChanged;
        server.PropertyChanged += SelectedServer_PropertyChanged;
    }

    private void SelectedServer_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender == _selectedServer &&
            _selectedServer is not null &&
            e.PropertyName is nameof(VpnServer.PingText) or nameof(VpnServer.PingMs) or nameof(VpnServer.PingBrush))
        {
            PingText.Text = _selectedServer.PingText;
            PingText.Foreground = _selectedServer.PingBrush;
        }
    }

    private async void PingSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedServer is null)
        {
            return;
        }

        await PingServersAsync([_selectedServer], "Pinging selected");
    }

    private async void PingGoFlyButton_Click(object sender, RoutedEventArgs e)
    {
        await PingServersAsync(_goFlyServers, "Pinging GoFly");
    }

    private async void PingExternalButton_Click(object sender, RoutedEventArgs e)
    {
        await PingServersAsync(_externalServers, "Pinging external");
    }

    private async Task PingServersAsync(IEnumerable<VpnServer> servers, string status)
    {
        if (_isBusy)
        {
            return;
        }

        SetBusy(true, status);

        try
        {
            foreach (var server in servers.ToList())
            {
                await _pingService.PingAsync(server);
            }

            StatusText.Text = "Ping complete";
        }
        finally
        {
            SetBusy(false);
            if (_selectedServer is not null)
            {
                PingText.Text = _selectedServer.PingText;
            }
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isConnected)
        {
            await DisconnectCurrentAsync();
            return;
        }

        if (_selectedServer is null)
        {
            StatusText.Text = "Select server";
            return;
        }

        ConnectButton.Content = "PREPARING";
        StartPreparingVisual();
        SetBusy(true, "Preparing");

        try
        {
            var result = await _backend.ConnectAsync(_selectedServer);
            _isConnected = result.IsConnected;
            StatusText.Text = result.IsConnected ? "Connected" : "Ready";
            BackendText.Text = result.Message;
            UpdateConnectionUi();
            AnimateConnectButton(result.IsConnected);

            if (result.IsConnected)
            {
                IpText.Text = "Checking...";
                _ = RefreshPublicIpAsync();
            }
        }
        finally
        {
            StopPreparingVisual();
            SetBusy(false);
        }
    }

    private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        await DisconnectCurrentAsync();
    }

    private async Task DisconnectCurrentAsync()
    {
        if (_isBusy)
        {
            return;
        }

        ConnectButton.Content = "STOPPING";
        StartPreparingVisual();
        SetBusy(true, "Disconnecting");

        try
        {
            var result = await _backend.DisconnectAsync();
            _isConnected = false;
            StatusText.Text = "Disconnected";
            BackendText.Text = result.Message;
            IpText.Text = "Disconnected";
            UpdateTrafficUi();
            AnimateConnectButton(false);
        }
        finally
        {
            StopPreparingVisual();
            SetBusy(false);
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _backend.DisconnectAsync().GetAwaiter().GetResult();
    }

    private void SetBusy(bool isBusy, string? status = null)
    {
        _isBusy = isBusy;

        if (!string.IsNullOrWhiteSpace(status))
        {
            StatusText.Text = status;
        }

        ConnectButton.IsEnabled = !isBusy;
        PingSelectedButton.IsEnabled = !isBusy;
        PingGoFlyButton.IsEnabled = !isBusy;
        PingExternalButton.IsEnabled = !isBusy;
        DisconnectButton.IsEnabled = !isBusy;
        if (!isBusy)
        {
            UpdateConnectionUi();
        }
    }

    private void UpdateConnectionUi()
    {
        ConnectButton.Content = _isConnected ? "DISCONNECT" : "CONNECT";
        ConnectButton.Background = new SolidColorBrush(_isConnected ? Color.FromRgb(255, 93, 108) : Color.FromRgb(33, 208, 122));
        DisconnectButton.IsEnabled = !_isBusy && _isConnected;
    }

    private void AnimateSplashExit()
    {
        var shellAnimation = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(380))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        ShellContent.BeginAnimation(OpacityProperty, shellAnimation);

        var splashAnimation = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(360))
        {
            BeginTime = TimeSpan.FromMilliseconds(160),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };

        splashAnimation.Completed += (_, _) => SplashOverlay.Visibility = Visibility.Collapsed;
        SplashOverlay.BeginAnimation(OpacityProperty, splashAnimation);
    }

    private void AnimateConnectButton(bool connected)
    {
        if (ConnectButton.RenderTransform is not ScaleTransform transform)
        {
            return;
        }

        var up = new DoubleAnimation(1, connected ? 1.045 : 0.965, TimeSpan.FromMilliseconds(140))
        {
            AutoReverse = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        transform.BeginAnimation(ScaleTransform.ScaleXProperty, up);
        transform.BeginAnimation(ScaleTransform.ScaleYProperty, up.Clone());
    }

    private void StartPreparingVisual()
    {
        ConnectParticleLayer.Visibility = Visibility.Visible;

        ConnectGlow.BeginAnimation(OpacityProperty, new DoubleAnimation(0.12, 0.62, TimeSpan.FromMilliseconds(760))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        });

        if (ConnectGlow.RenderTransform is ScaleTransform glowScale)
        {
            glowScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.88, 1.08, TimeSpan.FromMilliseconds(980))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            });
            glowScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.88, 1.08, TimeSpan.FromMilliseconds(980))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            });
        }

        AnimateParticle(ParticleOne, -68, -44, 0);
        AnimateParticle(ParticleTwo, 72, -38, 140);
        AnimateParticle(ParticleThree, 54, 62, 280);
        AnimateParticle(ParticleFour, -58, 66, 420);
        AnimateParticle(ParticleFive, 0, -82, 560);
    }

    private void StopPreparingVisual()
    {
        ConnectGlow.BeginAnimation(OpacityProperty, null);

        if (ConnectGlow.RenderTransform is ScaleTransform glowScale)
        {
            glowScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            glowScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            glowScale.ScaleX = 0.9;
            glowScale.ScaleY = 0.9;
        }

        foreach (var particle in new[] { ParticleOne, ParticleTwo, ParticleThree, ParticleFour, ParticleFive })
        {
            StopParticle(particle);
        }

        ConnectGlow.Opacity = 0;
        ConnectParticleLayer.Visibility = Visibility.Collapsed;
    }

    private static void AnimateParticle(Ellipse particle, double x, double y, int delayMs)
    {
        if (particle.RenderTransform is not TransformGroup group ||
            group.Children.OfType<ScaleTransform>().FirstOrDefault() is not { } scale ||
            group.Children.OfType<TranslateTransform>().FirstOrDefault() is not { } translate)
        {
            return;
        }

        var duration = TimeSpan.FromMilliseconds(980);
        var beginTime = TimeSpan.FromMilliseconds(delayMs);
        var easing = new SineEase { EasingMode = EasingMode.EaseInOut };

        particle.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 0.9, duration)
        {
            AutoReverse = true,
            BeginTime = beginTime,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = easing
        });
        translate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, x, duration)
        {
            AutoReverse = true,
            BeginTime = beginTime,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = easing
        });
        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, y, duration)
        {
            AutoReverse = true,
            BeginTime = beginTime,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = easing
        });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.55, 1.35, duration)
        {
            AutoReverse = true,
            BeginTime = beginTime,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = easing
        });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.55, 1.35, duration)
        {
            AutoReverse = true,
            BeginTime = beginTime,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = easing
        });
    }

    private static void StopParticle(Ellipse particle)
    {
        particle.BeginAnimation(OpacityProperty, null);
        particle.Opacity = 0;

        if (particle.RenderTransform is not TransformGroup group)
        {
            return;
        }

        foreach (var translate in group.Children.OfType<TranslateTransform>())
        {
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.X = 0;
            translate.Y = 0;
        }

        foreach (var scale in group.Children.OfType<ScaleTransform>())
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1;
            scale.ScaleY = 1;
        }
    }

    private async Task RefreshPublicIpAsync()
    {
        var ip = await _backend.GetPublicIpAsync();
        await Dispatcher.InvokeAsync(() => IpText.Text = ip);
    }

    private void UpdateTrafficUi()
    {
        var snapshot = _backend.GetTrafficSnapshot();

        DownloadRateText.Text = $"{FormatBytes(snapshot.DownloadBytesPerSecond)}/s";
        UploadRateText.Text = $"{FormatBytes(snapshot.UploadBytesPerSecond)}/s";
        TotalDownloadText.Text = FormatBytes(snapshot.DownloadBytes);
        TotalUploadText.Text = FormatBytes(snapshot.UploadBytes);

        _trafficPeers.Clear();
        foreach (var peer in snapshot.Peers)
        {
            _trafficPeers.Add(new TrafficPeerRow
            {
                Address = peer.Address,
                Download = FormatBytes(peer.DownloadBytes),
                Upload = FormatBytes(peer.UploadBytes),
                Total = FormatBytes(peer.DownloadBytes + peer.UploadBytes)
            });
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)Math.Max(0, bytes);
        var unit = 0;

        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.0} {units[unit]}";
    }
}
