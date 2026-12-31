using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using RdpManager.Core;
using RdpManager.Services;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = Wpf.Ui.Controls.TextBox;

namespace RdpManager
{
    /// <summary>Wybór, skąd brać hasło: z Waypointa albo z wpisu w menedżerze haseł. Używany w edycji serwera i profilu.</summary>
    public sealed class PasswordSourcePicker : StackPanel
    {
        private readonly ComboBox _source = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly StackPanel _details = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        private readonly TextBox _entry = new TextBox();
        private readonly TextBlock _hint, _result, _database;
        private readonly DockPanel _databaseRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        private readonly Wpf.Ui.Controls.Button _test;

        /// <summary>Zmieniono źródło; okno pokazuje wtedy albo chowa własne pole hasła.</summary>
        public event Action SourceChanged;

        private static PasswordManagerService Service => (Application.Current?.MainWindow as MainWindow)?.Passwords;

        public PasswordSourcePicker()
        {
            foreach (var (tag, text) in new[] { ("", L("S.pm.own")), ("OnePassword", "1Password"), ("Bitwarden", "Bitwarden"), ("KeePassXc", "KeePassXC"), ("ProtonPass", "Proton Pass") })
                _source.Items.Add(new ComboBoxItem { Content = text, Tag = tag });
            _source.SelectedIndex = 0;
            _source.SelectionChanged += (_, _) => { Refresh(); SourceChanged?.Invoke(); };
            System.Windows.Automation.AutomationProperties.SetAutomationId(_source, "PasswordSource");
            System.Windows.Automation.AutomationProperties.SetName(_source, L("S.pm.source"));
            System.Windows.Automation.AutomationProperties.SetAutomationId(_entry, "PasswordEntry");

            _hint = Text("TextSec");
            _result = Text("TextSec");
            _database = Text("TextSec");
            _database.VerticalAlignment = VerticalAlignment.Center;
            var choose = new Wpf.Ui.Controls.Button { Content = L("S.se.browse"), Margin = new Thickness(8, 0, 0, 0) };
            choose.Click += (_, _) => ChooseDatabase();
            DockPanel.SetDock(choose, Dock.Right);
            _databaseRow.Children.Add(choose);
            _databaseRow.Children.Add(_database);
            _test = new Wpf.Ui.Controls.Button { Content = L("S.pm.test"), Margin = new Thickness(0, 8, 0, 0) };
            _test.Click += async (_, _) => await TestAsync();
            System.Windows.Automation.AutomationProperties.SetAutomationId(_result, "PasswordTestResult");
            _entry.TextChanged += (_, _) => _result.Text = "";

            Children.Add(_source);
            Children.Add(_details);
            foreach (var x in new UIElement[] { _entry, _hint, _databaseRow, _test, _result }) _details.Children.Add(x);
            Refresh();
        }

        /// <summary>Wskazanie do zapisania; puste = hasło trzyma Waypoint. null = wybrano menedżera, ale wpis jest pusty albo niepoprawny.</summary>
        public string Reference
        {
            get => Kind is not { } kind ? "" : PasswordRef.Parse(new PasswordRef(kind, _entry.Text.Trim()).ToString())?.ToString();
            set
            {
                var r = PasswordRef.Parse(value);
                _entry.Text = r?.Entry ?? "";
                foreach (ComboBoxItem i in _source.Items) if ((string)i.Tag == (r?.Kind.ToString() ?? "")) _source.SelectedItem = i;
            }
        }

        public bool UsesManager => Kind != null;
        public Control EntryBox => _entry;

        private PasswordManagerKind? Kind => Enum.TryParse<PasswordManagerKind>((_source.SelectedItem as ComboBoxItem)?.Tag as string, out var k) ? k : null;

        private void Refresh()
        {
            _details.Visibility = Kind == null ? Visibility.Collapsed : Visibility.Visible;
            _result.Text = "";
            if (Kind is not { } kind) return;
            _entry.PlaceholderText = kind switch { PasswordManagerKind.OnePassword => "op://Praca/Serwer/password", PasswordManagerKind.ProtonPass => "pass://Praca/Serwer/password", PasswordManagerKind.Bitwarden => L("S.pm.ph.bitwarden"), _ => L("S.pm.ph.keepass") };
            _hint.Text = L("S.pm.hint." + kind);
            _databaseRow.Visibility = kind == PasswordManagerKind.KeePassXc ? Visibility.Visible : Visibility.Collapsed;
            ShowDatabase();
        }

        private void ShowDatabase()
        {
            string db = Service?.Database ?? "";
            _database.Text = db.Length == 0 ? L("S.pm.db.none") : string.Format(L("S.pm.db"), Path.GetFileName(db));
            _database.ToolTip = db.Length == 0 ? null : db;
        }

        private void ChooseDatabase()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = L("S.pm.db.pick"), Filter = "KeePass (*.kdbx)|*.kdbx|*.*|*.*" };
            if (Service == null || dlg.ShowDialog(Window.GetWindow(this)) != true) return;
            Service.Database = dlg.FileName;
            ShowDatabase();
        }

        private async System.Threading.Tasks.Task TestAsync()
        {
            if (Service == null) return;
            if (Reference is not { Length: > 0 } reference) { Show(L("S.pm.badref"), "Danger"); return; }
            _test.IsEnabled = false;
            Show(L("S.check.running"), "TextSec");
            try
            {
                await Service.ReadAsync(reference, Window.GetWindow(this));
                Show(L("S.pm.test.ok"), "Online");
            }
            catch (PasswordManagerException ex) { Show(PasswordManagerService.Describe(ex), "Danger"); }
            _test.IsEnabled = true;
        }

        private void Show(string text, string color)
        {
            _result.Text = text;
            _result.SetResourceReference(TextBlock.ForegroundProperty, color);
        }

        private static TextBlock Text(string color)
        {
            var t = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
            t.SetResourceReference(TextBlock.ForegroundProperty, color);
            t.SetResourceReference(TextBlock.FontSizeProperty, "FontSmall");
            return t;
        }

        private static string L(string key) => LocalizationManager.S(key);
    }
}
