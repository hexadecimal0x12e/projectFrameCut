using projectFrameCut.Editing;
using projectFrameCut.Render.RenderAPIBase.Resources;
using LocalizedResources;
using Microsoft.Maui.Controls.Shapes;
using projectFrameCut.ApplicationAPIBase.Project;
using Path = System.IO.Path;
using Switch = Microsoft.Maui.Controls.Switch;
using projectFrameCut.ApplicationAPIBase.Effect;
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.ApplicationAPIBase.Views.TabbedView;
using projectFrameCut.Asset;
using projectFrameCut.Controls;
using projectFrameCut.Render;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace projectFrameCut.DraftStuff;

public partial class DraftSettingPage
{
    #region remote

    private View BuildRemoteTab()
    {
        var session = parent.RemoteSession;
        if (session is null)
            return new Label { Text = Localized.DraftSettingPage_Remote_Status_Disconnected, Margin = 10 };

        var connection = session.Connection;
        var serverName = session.ServerName ?? connection?.Name ?? Localized.DraftPage_RemoteHttpRpc_RemoteProject;
        var status = new Label
        {
            Text = Localized.DraftSettingPage_Remote_Status_Checking,
            FontSize = 16,
            FontAttributes = FontAttributes.Bold,
            TextColor = Colors.Gray
        };
        var address = new Label { FontSize = 12, LineBreakMode = LineBreakMode.WordWrap };
        var serverId = new Label { FontSize = 12, LineBreakMode = LineBreakMode.WordWrap };
        var sessionRole = new Label { FontSize = 12, LineBreakMode = LineBreakMode.WordWrap };
        var lastChecked = new Label { FontSize = 12, TextColor = Colors.Gray };
        var error = new Label
        {
            FontSize = 12,
            TextColor = Colors.OrangeRed,
            LineBreakMode = LineBreakMode.WordWrap,
            IsVisible = false
        };
        var refresh = new Button
        {
            Text = Localized.DraftSettingPage_Remote_Refresh,
            HorizontalOptions = LayoutOptions.Start
        };
        var card = new Border
        {
            Padding = 14,
            Stroke = Colors.Gray,
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = 10 },
            Content = new VerticalStackLayout
            {
                Spacing = 6,
                Children =
                {
                    new Label
                    {
                        Text = serverName,
                        FontSize = 20,
                        FontAttributes = FontAttributes.Bold,
                        LineBreakMode = LineBreakMode.WordWrap
                    },
                    new Label
                    {
                        Text = session.IsLocalDaemon
                            ? Localized.DraftSettingPage_Remote_LocalDaemon
                            : Localized.DraftSettingPage_Remote_RemoteServer,
                        TextColor = Colors.Gray
                    },
                    new BoxView { HeightRequest = 1, Color = Colors.Gray, Opacity = 0.35, Margin = new Thickness(0, 4) },
                    status,
                    address,
                    serverId,
                    sessionRole,
                    lastChecked,
                    error
                }
            }
        };
        var root = new ScrollView
        {
            Content = new VerticalStackLayout { Padding = 10, Spacing = 12, Children = { card, refresh } }
        };
        int checking = 0;
        bool? connected = null;
        CancellationTokenSource? monitor = null;

        UpdateConnectionInfo();
        refresh.Clicked += async (_, _) =>
        {
            refresh.IsEnabled = false;
            try { await CheckAsync(CancellationToken.None, true); }
            finally { refresh.IsEnabled = true; }
        };
        root.Loaded += (_, _) => UpdateMonitor();
        root.Unloaded += (_, _) => StopMonitor();
        root.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(VisualElement.IsVisible)) UpdateMonitor();
        };
        return root;

        void UpdateMonitor()
        {
            if (!root.IsVisible)
            {
                StopMonitor();
                return;
            }
            if (monitor is not null) return;
            monitor = new();
            _ = MonitorAsync(monitor.Token);
        }

        void StopMonitor()
        {
            monitor?.Cancel();
            monitor?.Dispose();
            monitor = null;
        }

        void UpdateConnectionInfo()
        {
            var current = session.Connection;
            if (current is RemoteServerConnection http)
            {
                address.Text = Localized.DraftSettingPage_Remote_Address(
                    (http.ActiveAddress ?? http.Addresses.FirstOrDefault())?.AbsoluteUri ?? "-");
            }
            else if (current is DaemonServerConnection daemon)
            {
                address.Text = $"Daemon PID {daemon.Descriptor.ProcessId} | {(daemon.Descriptor.IsUnixSocket ? $"Socket {daemon.Descriptor.SocketPath}" : @$"Named pipe \\.\pipe\{daemon.Descriptor.PipeName}")}";
            }
            var id = session.ServerId ?? current?.Manifest?.ServerId;
            serverId.Text = Localized.DraftSettingPage_Remote_ServerId(id?.ToString("D") ?? "-");
            var roleText = FormatSessionRole(session.SessionRole);
            var sessionIdText = session.SessionInfo is { SessionId: var sid } && sid != Guid.Empty ? sid.ToString("D") : "-";
            sessionRole.Text = $"{roleText} · Session {sessionIdText}";
        }

        async Task CheckAsync(CancellationToken ct, bool showChecking)
        {
            if (Interlocked.Exchange(ref checking, 1) != 0) return;
            try
            {
                if (showChecking)
                {
                    status.Text = Localized.DraftSettingPage_Remote_Status_Checking;
                    status.TextColor = Colors.Gray;
                    error.IsVisible = false;
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                Stopwatch latency = Stopwatch.StartNew();
                await session.Editing.GetRevisionAsync(timeout.Token);
                latency.Stop();
                connected = true;
                status.Text = Localized.DraftSettingPage_Remote_Status_Connected;
                status.TextColor = Colors.Green;
                error.IsVisible = false;
                lastChecked.Text = Localized.DraftSettingPage_Remote_LastChecked(DateTime.Now.ToString("T"), latency.Elapsed.TotalMilliseconds);
                UpdateConnectionInfo();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (connected != false) Logger.Log(ex, "Check remote server connection", this);
                connected = false;
                status.Text = Localized.DraftSettingPage_Remote_Status_Disconnected;
                status.TextColor = Colors.OrangeRed;
                error.Text = ex.Message;
                error.IsVisible = true;
                lastChecked.Text = Localized.DraftSettingPage_Remote_LastChecked(DateTime.Now.ToString("T"), 0);
                UpdateConnectionInfo();
            }
            finally
            {
                Interlocked.Exchange(ref checking, 0);
            }
        }

        async Task MonitorAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await CheckAsync(ct, connected is null);
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }

    #endregion
}
