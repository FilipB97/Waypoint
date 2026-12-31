using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using RdpManager.Core;
using RdpManager.Services;

namespace RdpManager
{
    /// <summary>Podgląd importu z Proton Pass: który wpis da hasło któremu serwerowi. Niepewne dopasowania wybiera użytkownik.</summary>
    public partial class ProtonPassImportWindow
    {
        private readonly List<(ProtonPassExport.Match Match, ComboBox Box)> _rows = new List<(ProtonPassExport.Match, ComboBox)>();

        /// <summary>Zatwierdzone pary serwer (albo profil) i wpis.</summary>
        public List<(ProtonPassExport.Target Target, ProtonPassExport.Login Login)> Chosen { get; } = new List<(ProtonPassExport.Target, ProtonPassExport.Login)>();

        /// <param name="replaces">Id serwerów i profili, które mają już inne zapisane hasło.</param>
        /// <param name="rest">Zdanie o serwerach, których nie ma na liście.</param>
        public ProtonPassImportWindow(IEnumerable<ProtonPassExport.Match> matches, ISet<string> replaces, string rest)
        {
            InitializeComponent();
            foreach (var m in matches)
            {
                var row = new Grid { Margin = new Thickness(0, 0, 0, 12) };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });

                bool profile = m.Target.Host.Length == 0;
                string who = m.Target.Domain.Length > 0 && m.Target.User.Length > 0 ? m.Target.Domain + "\\" + m.Target.User : m.Target.User;
                var left = new StackPanel { Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
                left.Children.Add(Text(m.Target.Name.Length > 0 ? m.Target.Name : m.Target.Host, "TextPrim", "FontBody", FontWeights.SemiBold));
                left.Children.Add(Text(string.Join(", ", new[] { profile ? L("S.proton.profile") : m.Target.Host, who }.Where(x => x.Length > 0)), "TextTer", "FontSmall", FontWeights.Normal));
                if (replaces.Contains(m.Target.Id)) left.Children.Add(Text(L("S.proton.replaces"), "Accent", "FontSmall", FontWeights.Normal));

                var box = new ComboBox { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch };
                box.Items.Add(new ComboBoxItem { Content = L("S.proton.skip") });
                foreach (var l in m.Logins)
                    box.Items.Add(new ComboBoxItem { Content = l.Name.Length > 0 ? l.Title + " (" + l.Name + ")" : l.Title, ToolTip = l.Vault.Length > 0 ? string.Format(L("S.proton.vault"), l.Vault) : null });
                box.SelectedIndex = m.Selected + 1;
                box.SelectionChanged += (_, _) => Count();
                System.Windows.Automation.AutomationProperties.SetName(box, m.Target.Name);
                Grid.SetColumn(box, 1);
                row.Children.Add(left);
                row.Children.Add(box);
                List.Children.Add(row);
                _rows.Add((m, box));
            }
            Rest.Text = rest;
            Rest.Visibility = rest.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Count();
        }

        private void Count()
        {
            int n = _rows.Count(r => r.Box.SelectedIndex > 0);
            SaveBtn.Content = string.Format(L("S.proton.save"), n);
            SaveBtn.IsEnabled = n > 0;
        }

        private static TextBlock Text(string text, string color, string size, FontWeight weight)
        {
            var t = new TextBlock { Text = text, FontWeight = weight, TextTrimming = TextTrimming.CharacterEllipsis };
            t.SetResourceReference(TextBlock.ForegroundProperty, color);
            t.SetResourceReference(TextBlock.FontSizeProperty, size);
            return t;
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            foreach (var (match, box) in _rows) if (box.SelectedIndex > 0) Chosen.Add((match.Target, match.Logins[box.SelectedIndex - 1]));
            DialogResult = true;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

        private static string L(string key) => LocalizationManager.S(key);
    }
}
