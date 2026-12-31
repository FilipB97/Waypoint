using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RdpManager.Core;
using RdpManager.Models;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace RdpManager
{
    /// <summary>Okno „Sprawdź połączenie": cztery kroki z wynikiem na żywo i wniosek, co zrobić dalej.</summary>
    public sealed class ConnectionCheckWindow : Window
    {
        private readonly ServerInfo _server;
        private readonly string _title;
        private readonly Dictionary<CheckStep, (ContentControl Icon, TextBlock Detail)> _rows = new Dictionary<CheckStep, (ContentControl, TextBlock)>();
        private readonly TextBlock _verdict, _hint;
        private readonly Border _result;
        private readonly Wpf.Ui.Controls.Button _again, _copy;
        private readonly Func<System.Threading.Tasks.Task<TailscaleStatus>> _tailscale;
        private ConnectionCheck _check;
        private CancellationTokenSource _cts;

        /// <param name="server">Komputer, który sprawdzamy (przy połączeniu przez inny serwer: ten pierwszy na trasie).</param>
        /// <param name="note">Dodatkowe zdanie pod tytułem albo null.</param>
        /// <param name="tailscale">Pyta o stan Tailscale, gdy adres może do niego należeć; null = bez podpowiedzi.</param>
        public ConnectionCheckWindow(ServerInfo server, string name, string note, Func<System.Threading.Tasks.Task<TailscaleStatus>> tailscale = null)
        {
            _tailscale = tailscale;
            _server = server;
            _title = F("S.check.title", name);
            Title = _title;
            Width = 548;
            SizeToContent = SizeToContent.Height;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            UseLayoutRounding = true;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

            var body = new StackPanel { Margin = new Thickness(24, 22, 24, 22) };
            body.Children.Add(Text(_title, "TextPrim", 17, FontWeights.SemiBold));
            var sub = Text(server.Host + ":" + server.Port + (note == null ? "" : "\n" + note), "TextSec", 13);
            sub.Margin = new Thickness(0, 4, 0, 12);
            body.Children.Add(sub);

            foreach (var step in Enum.GetValues<CheckStep>())
            {
                var icon = new ContentControl { Width = 20, Height = 20, Focusable = false, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 12, 0) };
                var label = Text(L("S.check.step." + step), "TextPrim", 13);
                label.Width = 92;
                var detail = Text("", "TextSec", 13);
                System.Windows.Automation.AutomationProperties.SetAutomationId(detail, "Check" + step);
                var row = new DockPanel { Margin = new Thickness(0, 7, 0, 7) };
                row.Children.Add(icon);
                row.Children.Add(label);
                row.Children.Add(detail);
                body.Children.Add(row);
                _rows[step] = (icon, detail);
            }

            _verdict = Text("", "TextPrim", 13, FontWeights.SemiBold);
            System.Windows.Automation.AutomationProperties.SetAutomationId(_verdict, "CheckVerdict");
            _hint = Text("", "TextSec", 13);
            _hint.Margin = new Thickness(0, 3, 0, 0);
            System.Windows.Automation.AutomationProperties.SetAutomationId(_hint, "CheckHint");
            _result = new Border
            {
                Background = Res("Elevated"), CornerRadius = Radii.Xs, Padding = new Thickness(14, 11, 14, 11), Margin = new Thickness(0, 12, 0, 0),
                Child = new StackPanel { Children = { _verdict, _hint } }
            };
            body.Children.Add(_result);

            _copy = Button("S.m.copy", ControlAppearance.Secondary, Copy);
            _again = Button("S.check.again", ControlAppearance.Secondary, Run);
            var close = Button("S.check.close", ControlAppearance.Primary, Close);
            close.IsDefault = true;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 14, 24, 14), Children = { _copy, _again, close } };
            var footer = new Border { Background = Res("RailBg"), CornerRadius = new CornerRadius(0, 0, 11, 11), Child = buttons };
            var stack = new DockPanel();
            DockPanel.SetDock(footer, Dock.Bottom);
            stack.Children.Add(footer);
            stack.Children.Add(body);
            Content = new Border
            {
                Margin = new Thickness(24), CornerRadius = Radii.Md, Background = Res("Panel"), BorderBrush = Res("Border"), BorderThickness = new Thickness(1),
                Effect = TryFindResource("ShadowLg") as System.Windows.Media.Effects.Effect, Child = stack
            };
            MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
            KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
            Loaded += (_, _) => { close.Focus(); Run(); };
            Closed += (_, _) => _cts?.Cancel();
        }

        private async void Run()
        {
            _cts?.Cancel();
            var cts = _cts = new CancellationTokenSource();
            var check = _check = new ConnectionCheck(_server.Host, _server.Port, _server.Protocol, implicitTls: _server.FtpEncryption == 1);
            _again.IsEnabled = _copy.IsEnabled = false;
            _verdict.Text = L("S.check.running");
            _hint.Text = "";
            _hint.Visibility = Visibility.Collapsed;
            try
            {
                await check.RunAsync(() => { if (!cts.IsCancellationRequested) Show(check); }, cts.Token);
                if (cts.IsCancellationRequested) return;
                _verdict.Text = F("S.check." + check.Verdict, check.Port, MainWindow.ProtocolLabel(check.Protocol));
                _hint.Text = F("S.check." + check.Verdict + ".hint", check.Port, MainWindow.ProtocolLabel(check.Protocol));
                if (await TailscaleHintAsync(check) is { } better) _hint.Text = better;
                if (cts.IsCancellationRequested) return;
                _hint.Visibility = Visibility.Visible;
                _again.IsEnabled = _copy.IsEnabled = true;
            }
            catch (OperationCanceledException) { /* okno zamknięte albo sprawdzamy od nowa */ }
            catch (Exception ex)
            {
                _verdict.Text = ex.Message;
                _again.IsEnabled = true;
            }
        }

        // Komputer z sieci Tailscale nie odpowiada: wiemy więcej niż „sprawdź VPN".
        private async System.Threading.Tasks.Task<string> TailscaleHintAsync(ConnectionCheck c)
        {
            if (_tailscale == null || c.Verdict is not (CheckVerdict.NameUnknown or CheckVerdict.HostSilent or CheckVerdict.Unreachable or CheckVerdict.PortFiltered)) return null;
            var status = await _tailscale();
            var advice = TailscaleStatus.Advise(c.Host, status);
            if (advice == TailscaleAdvice.None) return null;
            return F("S.ts.advice." + advice, c.Port, status?.Find(c.Host)?.LastSeen?.ToLocalTime().ToString("g", LocalizationManager.Culture) ?? "?");
        }

        private void Show(ConnectionCheck c)
        {
            foreach (var (step, row) in _rows)
            {
                var state = c.State(step);
                row.Detail.Text = Detail(c, step);
                if (state == CheckState.Running)
                {
                    if (row.Icon.Content is not ProgressRing) row.Icon.Content = new ProgressRing { IsIndeterminate = true, Width = 16, Height = 16 };
                    continue;
                }
                var (symbol, color) = state switch
                {
                    CheckState.Ok => (SymbolRegular.CheckmarkCircle20, "Online"),
                    CheckState.Note => (SymbolRegular.Info20, "TextSec"),
                    CheckState.Failed => (SymbolRegular.DismissCircle20, "Danger"),
                    _ => (SymbolRegular.Circle20, "TextSec")
                };
                row.Icon.Content = new SymbolIcon { Symbol = symbol, FontSize = 18, Foreground = Res(color) };
            }
        }

        private static string Detail(ConnectionCheck c, CheckStep step)
        {
            var state = c.State(step);
            if (state is CheckState.Waiting or CheckState.Running) return "";
            if (state == CheckState.Skipped) return L("S.check.skipped");
            switch (step)
            {
                case CheckStep.Name:
                    return state == CheckState.Failed ? L("S.check.name.none")
                        : c.HostIsIp ? L("S.check.name.ip")
                        : string.Join(", ", c.Addresses.Take(3)) + " · " + F("S.check.ms", c.NameMs);
                case CheckStep.Ping:
                    return c.PingMs is { } ms ? F("S.check.ms", Math.Max(1, ms)) : L("S.check.ping.none");
                case CheckStep.Port:
                    return c.PortState == PortResult.Open ? F("S.check.port.open", c.Port, Math.Max(1, c.PortMs)) : F("S.check.port." + c.PortState, c.Port);
                default:
                    return c.Service is ServiceResult.Expected or ServiceResult.Different && c.Banner.Length > 0 ? c.Banner : L("S.check.service." + c.Service);
            }
        }

        private void Copy()
        {
            var sb = new StringBuilder(_title).AppendLine().AppendLine(_server.Host + ":" + _server.Port).AppendLine();
            foreach (var step in _rows.Keys) sb.AppendLine(L("S.check.step." + step) + ": " + Detail(_check, step));
            sb.AppendLine().AppendLine(_verdict.Text).Append(_hint.Text);
            try { Clipboard.SetText(sb.ToString()); }
            catch (System.Runtime.InteropServices.COMException) { /* schowek zajęty przez inny program */ }
        }

        private static string L(string key) => LocalizationManager.S(key);
        private static string F(string key, params object[] args) => string.Format(L(key), args);
        private Brush Res(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;

        private TextBlock Text(string text, string color, double size, FontWeight? weight = null) => new TextBlock
        {
            Text = text, Foreground = Res(color), FontSize = size, FontWeight = weight ?? FontWeights.Normal, TextWrapping = TextWrapping.Wrap, LineHeight = size + 7
        };

        private Wpf.Ui.Controls.Button Button(string key, ControlAppearance look, Action click)
        {
            var b = new Wpf.Ui.Controls.Button { Content = L(key), Appearance = look, MinWidth = 100, Margin = new Thickness(8, 0, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Center };
            b.Click += (_, _) => click();
            return b;
        }
    }
}
