using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RdpManager.Core;
using RdpManager.Models;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;

namespace RdpManager.Controllers
{
    /// <summary>Pulpit (przegląd) i strona serwera. Obie budowane od nowa przy wejściu, bo są małe i zawsze aktualne.</summary>
    internal sealed class PagesController
    {
        private readonly MainWindow _owner;
        private ServerInfo _server;   // serwer pokazany na stronie
        private bool _allRecent;      // „Pokaż wszystkie" na Pulpicie

        private static string L(string key) => LocalizationManager.S(key);
        private static string F(string key, params object[] args) => string.Format(L(key), args);

        public PagesController(MainWindow owner) => _owner = owner;

        // ---------- Pulpit ----------

        internal void BuildHome()
        {
            var host = _owner.HomePanel;
            host.Children.Clear();

            var all = _owner._vm.RecentServers().Where(s => s.Protocol != RemoteProtocol.Rest).ToList();
            var recent = _allRecent ? all : all.Take(6).ToList();
            if (recent.Count > 0)
            {
                var used = ReadLog(lines => ConnectionHistory.LastUsed(recent, lines)) ?? new Dictionary<ServerInfo, DateTime>();
                host.Children.Add(Section("S.home.recent", all.Count <= 6 ? null
                    : Link(_allRecent ? "S.home.less" : "S.home.all", () => { _allRecent = !_allRecent; BuildHome(); })));
                host.Children.Add(Cards(recent.Select(s => RecentCard(s, used.TryGetValue(s, out var d) ? ShortDay(d) : null))));
            }

            var bad = HomeModel.Unreachable(_owner._vm.Servers, recent, _owner._tree.WasProbed);
            if (bad.Count > 0) host.Children.Add(Section("S.home.check"));
            foreach (var s in bad)
                host.Children.Add(Card(SymbolRegular.PlugDisconnected24, F("S.home.noanswer", s.Name), MainWindow.DisplayHost(s),
                    Action("S.home.diagnose", () => _owner.DiagnoseServer(s))));

            BuildTailscale(host);

            var sets = HomeModel.Sets(_owner._vm.Servers);
            if (sets.Count > 0)
            {
                host.Children.Add(Section("S.home.sets"));
                host.Children.Add(Cards(sets.Select(set =>
                {
                    var card = Card(SymbolRegular.Flash24, set.Name, F("S.cmd.openset.sub", set.Servers.Count), Link("S.home.open", () => OpenAll(set.Servers)));
                    card.Margin = new Thickness(4);
                    return card;
                })));
            }

            if (host.Children.Count == 0) host.Children.Add(Text(L("S.home.empty"), "TextSec"));
        }

        private bool _allDevices;

        /// <summary>Komputery z sieci Tailscale: te z listy serwerów łączymy, pozostałe można dodać.</summary>
        private void BuildTailscale(Panel host)
        {
            if (!_owner._settings.TailscaleOnHome) return;
            _ = _owner.Tailscale.GetAsync();   // zmiana stanu odświeży stronę
            var status = _owner.Tailscale.Status;
            if (status == null) return;
            if (!status.Running)
            {
                // Wyłączony Tailscale jest wart miejsca tylko wtedy, gdy ktoś z listy go potrzebuje.
                int waiting = _owner._vm.Servers.Count(s => TailscaleStatus.IsTailscaleHost(HostOf(s)));
                if (waiting == 0) return;
                host.Children.Add(Section("S.home.tailscale"));
                host.Children.Add(Card(SymbolRegular.Router24, L(status.NeedsLogin ? "S.ts.login" : "S.ts.off"), F("S.ts.waiting", waiting),
                    Action("S.ts.open", () => { if (!Services.TailscaleService.OpenApp()) _owner.SetStatus(L("S.ts.openfail"), StatusKind.Info); })));
                return;
            }
            if (status.Devices.Count == 0) return;
            var shown = _allDevices ? status.Devices : status.Devices.Take(6).ToList();
            host.Children.Add(Section("S.home.tailscale", status.Devices.Count <= 6 ? null
                : Link(_allDevices ? "S.home.less" : "S.home.all", () => { _allDevices = !_allDevices; BuildHome(); })));
            host.Children.Add(Cards(shown.Select(DeviceCard)));
        }

        private static string HostOf(ServerInfo s) => Uri.TryCreate(s.Host, UriKind.Absolute, out var u) && u.Host.Length > 0 ? u.Host : s.Host;

        private FrameworkElement DeviceCard(TailscaleDevice d)
        {
            var server = _owner._vm.Servers.FirstOrDefault(s => d.Matches(s.Host));
            string state = d.Online ? L("S.ts.online") : d.LastSeen is { } seen ? F("S.ts.seen", ShortDay(seen.ToLocalTime())) : L("S.ts.offline");
            var icon = new SymbolIcon { Symbol = SymbolRegular.Desktop24, FontSize = 22, Foreground = _owner.Res(d.Online ? "Online" : "TextSec"), VerticalAlignment = VerticalAlignment.Center };
            var card = Frame(Row(icon, d.Name, state, server != null ? Link("S.connect", () => _owner.LaunchServer(server, true)) : Link("S.ts.add", () => AddDevice(d))));
            card.Margin = new Thickness(4);
            card.ToolTip = d.Host + "\n" + d.Ip;
            return card;
        }

        private void AddDevice(TailscaleDevice d)
        {
            var p = d.SuggestedProtocol;
            _owner.AddServer(new ServerInfo
            {
                Name = d.Name, Host = d.Host, Protocol = p, Port = p == RemoteProtocol.Rdp ? 3389 : p == RemoteProtocol.Vnc ? 5900 : 22,
                Group = "Tailscale", Status = ServerStatus.Offline, RedirectClipboard = _owner._settings.DefaultRedirectClipboard,
                RedirectDrives = _owner._settings.DefaultRedirectDrives, RedirectPrinters = _owner._settings.DefaultRedirectDrives
            });
            if (_owner.HomeView.IsVisible) BuildHome();
        }

        /// <summary>Po sprawdzeniu serwerów lista „Do sprawdzenia" mogła się zmienić. Nie podmieniamy strony pod klawiaturą.</summary>
        internal void OnProbed()
        {
            if (_owner.HomeView.IsVisible && !_owner.HomePanel.IsKeyboardFocusWithin) BuildHome();
        }

        internal void OpenAll(IEnumerable<ServerInfo> servers)
        {
            foreach (var s in servers.ToList()) _owner.LaunchServer(s, true);
        }

        private static System.Windows.Controls.Primitives.UniformGrid Cards(IEnumerable<UIElement> cards)
        {
            var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(-4, 0, -4, 0) };
            foreach (var c in cards) grid.Children.Add(c);
            return grid;
        }

        private FrameworkElement RecentCard(ServerInfo s, string used)
        {
            string sub = MainWindow.ProtocolLabel(s.Protocol) + (string.IsNullOrWhiteSpace(s.Group) ? "" : " · " + s.Group);
            var btn = new Button
            {
                Style = (Style)_owner.FindResource("CardBtn"), Margin = new Thickness(4), Content = Row(ServerIcon(s, 22), s.Name, sub, used == null ? null : Text(used, "TextSec", "FontSmall")),
                ToolTip = MainWindow.DisplayHost(s)
            };
            System.Windows.Automation.AutomationProperties.SetName(btn, s.Name);
            btn.Click += (_, __) => _owner.LaunchServer(s, true);
            btn.ContextMenu = new ContextMenu();   // bez menu WPF nie zgłasza ContextMenuOpening
            btn.ContextMenuOpening += (_, __) => btn.ContextMenu = _owner._tree.BuildServerContextMenu(s);
            return btn;
        }

        // ---------- Strona serwera ----------

        internal void ShowServer(ServerInfo server)
        {
            _server = server;
            _owner.ShowView("Server");
        }

        internal void BuildServer()
        {
            var host = _owner.ServerPanel;
            host.Children.Clear();
            var s = _server;
            if (s == null || !_owner._vm.Servers.Contains(s))   // usunięty w międzyczasie
            {
                _server = null;
                host.Children.Add(Text(L("S.page.gone"), "TextSec"));
                return;
            }

            // Nagłówek
            var head = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            head.ColumnDefinitions.Add(new ColumnDefinition());
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var title = new StackPanel();
            var name = Text(s.Name, "TextPrim", "FontHeading");
            name.FontWeight = FontWeights.SemiBold;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            title.Children.Add(name);
            title.Children.Add(Text(Subtitle(s), "TextSec"));
            var left = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            var icon = ServerIcon(s, 30);
            icon.Margin = new Thickness(0, 0, 16, 0);
            left.Children.Add(icon);
            left.Children.Add(title);
            head.Children.Add(left);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(actions, 1);
            actions.Children.Add(Action("S.page.edit", () => _owner.EditServer(s)));
            var connect = Action("S.connect", () => _owner.LaunchServer(s, true));
            connect.Appearance = ControlAppearance.Primary;
            connect.Margin = new Thickness(8, 0, 0, 0);
            actions.Children.Add(connect);
            head.Children.Add(actions);
            host.Children.Add(head);

            // Połączenie
            host.Children.Add(Section("S.page.connection"));
            string address = s.Protocol switch
            {
                RemoteProtocol.Http or RemoteProtocol.Rest or RemoteProtocol.Glass => L("S.page.address"),   // adres niesie port
                RemoteProtocol.Serial => F("S.page.serial", s.Port),
                _ => F("S.page.addressport", s.Port)
            };
            host.Children.Add(Card(SymbolRegular.Globe24, s.Host, address, Action("S.m.copy", () => _owner.CopyToClipboard(s.Host))));
            string user = s.UseWindowsAccount ? L("S.winauth") : _owner.EffUser(s);
            if (!string.IsNullOrWhiteSpace(user))
                host.Children.Add(Card(SymbolRegular.Person24, user, LoginDetails(s), null));
            if (s.IsOverSsh && _owner._vm.Servers.FirstOrDefault(x => x.Id == s.SshServerId) is { } jump)
                host.Children.Add(Card(SymbolRegular.ServerLink16, jump.Name, L("S.page.jump"), null));
            if (s.Protocol != RemoteProtocol.Rest)
            {
                var auto = new ToggleSwitch { IsChecked = _owner.IsAutoConnect(s) };
                System.Windows.Automation.AutomationProperties.SetName(auto, L("S.page.autostart"));
                auto.Click += (_, __) => _owner.SetAutoConnect(s, auto.IsChecked == true);
                host.Children.Add(Card(SymbolRegular.Power24, L("S.page.autostart"), L("S.page.autostart.sub"), auto));
            }

            // Tunele
            var tunnels = s.Protocol == RemoteProtocol.Ssh ? s.Tunnels ?? new List<string>() : new List<string>();
            var parsed = tunnels.Where(t => TunnelSpec.TryParse(t, out _, out _, out _)).ToList();
            if (parsed.Count > 0) host.Children.Add(Section("S.page.tunnels"));
            foreach (var t in parsed)
            {
                TunnelSpec.TryParse(t, out int local, out string to, out int port);
                host.Children.Add(Card(SymbolRegular.PlugConnected24, "localhost:" + local, F("S.page.tunnelto", to + ":" + port), null));
            }

            if (!string.IsNullOrWhiteSpace(s.Notes))
            {
                host.Children.Add(Section("S.page.notes"));
                var note = Text(s.Notes.Trim(), "TextPrim");
                note.TextWrapping = TextWrapping.Wrap;
                host.Children.Add(Frame(note));
            }

            // Historia
            var history = History(s);
            if (history.Count > 0) host.Children.Add(Section("S.page.history"));
            foreach (var h in history)
                host.Children.Add(Card(SymbolRegular.History24, Day(h.Start) + ", " + h.Start.ToString("t", LocalizationManager.Culture),
                    h.Length is { } len ? Duration(len) : null, null));
        }

        private string Subtitle(ServerInfo s)
        {
            string p = MainWindow.ProtocolLabel(s.Protocol);
            switch (RowStatus.For(s, _owner._tree.WasProbed(s), showLatency: true))
            {
                case RowStatus.Kind.Offline: return F("S.page.sub.offline", p);
                case RowStatus.Kind.Latency: return F("S.page.sub.latency", p, RdpUtils.FormatLatency(s.LatencyMs));
                default: return string.IsNullOrWhiteSpace(s.Group) ? p : p + " · " + s.Group;
            }
        }

        private string LoginDetails(ServerInfo s)
        {
            if (s.UseWindowsAccount) return L("S.page.login");
            if (s.SshAgent) return L("S.page.agent");
            if (!string.IsNullOrWhiteSpace(s.PrivateKeyPath)) return F("S.page.key", Path.GetFileName(s.PrivateKeyPath));
            if (Core.PasswordRef.Parse(_owner.EffPasswordRef(s)) is { } r) return F("S.page.manager", Core.PasswordRef.DisplayName(r.Kind));
            return L(!string.IsNullOrEmpty(s.CredentialProfileId) ? "S.page.profile" : s.SavePassword ? "S.page.savedpass" : "S.page.login");
        }

        private static List<ConnectionHistory.Entry> History(ServerInfo s)
            => ReadLog(lines => ConnectionHistory.For(s, lines, 5)) ?? new List<ConnectionHistory.Entry>();

        private static T ReadLog<T>(Func<IEnumerable<string>, T> read) where T : class
        {
            try
            {
                string path = Path.Combine(SettingsStore.Dir, "connections.log");
                if (File.Exists(path)) return read(File.ReadLines(path));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }

        private static string ShortDay(DateTime d)
            => d.Date == DateTime.Today || d.Date == DateTime.Today.AddDays(-1) ? Day(d).ToLower(LocalizationManager.Culture)
             : d.ToString("d MMM", LocalizationManager.Culture);

        private static string Day(DateTime d)
            => d.Date == DateTime.Today ? L("S.page.today") : d.Date == DateTime.Today.AddDays(-1) ? L("S.page.yesterday") : d.ToString("d", LocalizationManager.Culture);

        private static string Duration(TimeSpan t)
            => t.TotalMinutes < 1 ? L("S.page.lessmin") : t.TotalHours < 1 ? F("S.page.min", (int)t.TotalMinutes) : F("S.page.hours", (int)t.TotalHours, t.Minutes);

        // ---------- Wspólne klocki ----------

        internal SymbolIcon ServerIcon(ServerInfo s, double size) => new SymbolIcon
        {
            Symbol = MainWindow.ProtocolSymbol(s.Protocol), FontSize = size, Foreground = _owner.ServerIconBrush(s),
            VerticalAlignment = VerticalAlignment.Center
        };

        private TextBlock Text(string text, string color, string size = "FontBody") => new TextBlock
        {
            Text = text, Foreground = _owner.Res(color), FontSize = (double)_owner.FindResource(size)
        };

        private FrameworkElement Section(string key, UIElement end = null)
        {
            var row = new DockPanel { Margin = new Thickness(0, 14, 0, 0), MinHeight = 38, LastChildFill = false };
            var t = Text(L(key), "TextPrim");
            t.FontWeight = FontWeights.SemiBold;
            t.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(t);
            if (end != null) { DockPanel.SetDock(end, Dock.Right); row.Children.Add(end); }
            return row;
        }

        private Button Link(string key, Action run)
        {
            var b = new Button { Style = (Style)_owner.FindResource("LinkBtn"), Content = L(key), VerticalAlignment = VerticalAlignment.Center };
            b.Click += (_, __) => run();
            return b;
        }

        private static Wpf.Ui.Controls.Button Action(string key, Action run)
        {
            var b = new Wpf.Ui.Controls.Button { Content = key == null ? null : L(key), VerticalAlignment = VerticalAlignment.Center };
            b.Click += (_, __) => run();
            return b;
        }

        private Border Frame(UIElement child) => new Border
        {
            Background = _owner.Res("Panel"), CornerRadius = Radii.Sm,
            Padding = new Thickness(16, 9, 16, 9), Margin = new Thickness(0, 0, 0, 4), MinHeight = 52, Child = child
        };

        private Border Card(SymbolRegular symbol, string title, string sub, UIElement end)
            => Frame(Row(new SymbolIcon { Symbol = symbol, FontSize = 20, Foreground = _owner.Res("TextSec"), VerticalAlignment = VerticalAlignment.Center }, title, sub, end));

        /// <summary>Ikona, nazwa z opisem pod spodem i element po prawej. Używany też w wierszach Ctrl+K.</summary>
        internal Grid Row(UIElement icon, string title, string sub, UIElement end)
        {
            var g = new Grid { VerticalAlignment = VerticalAlignment.Center };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(icon);

            var texts = new StackPanel { Margin = new Thickness(14, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            var t = Text(title, "TextPrim");
            t.TextTrimming = TextTrimming.CharacterEllipsis;
            texts.Children.Add(t);
            if (!string.IsNullOrWhiteSpace(sub))
            {
                var d = Text(sub, "TextSec", "FontSmall");
                d.TextTrimming = TextTrimming.CharacterEllipsis;
                texts.Children.Add(d);
            }
            Grid.SetColumn(texts, 1);
            g.Children.Add(texts);
            if (end is FrameworkElement fe) { fe.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(fe, 2); g.Children.Add(fe); }
            return g;
        }
    }
}
