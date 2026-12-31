using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RdpManager.Core;
using Wpf.Ui.Controls;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxResult = System.Windows.MessageBoxResult;
using TextBlock = System.Windows.Controls.TextBlock;

namespace RdpManager
{
    /// <summary>
    /// Komunikaty i pytania w wyglądzie aplikacji, zamiast systemowego MessageBox. Osobne okno, a nie nakładka,
    /// bo nad pulpitem zdalnym (własny HWND) żaden element WPF by się nie narysował.
    /// </summary>
    public static class AppMessage
    {
        /// <summary>Zamiennik MessageBox.Show o tych samych argumentach.</summary>
        public static MessageBoxResult Show(string text, string title, MessageBoxButton buttons = MessageBoxButton.OK,
            MessageBoxImage image = MessageBoxImage.None, MessageBoxResult defaultResult = MessageBoxResult.None)
            => Show(null, text, title, buttons, image, defaultResult);

        public static MessageBoxResult Show(Window owner, string text, string title, MessageBoxButton buttons = MessageBoxButton.OK,
            MessageBoxImage image = MessageBoxImage.None, MessageBoxResult defaultResult = MessageBoxResult.None)
        {
            string yes = null, no = null;
            if (buttons == MessageBoxButton.OK || buttons == MessageBoxButton.OKCancel) yes = "OK";
            else { yes = L("S.yes"); no = L("S.no"); }
            return Run(new Dialog(text, title, buttons, image, defaultResult, yes, no, danger: false, code: null), owner);
        }

        /// <summary>Pytanie z nazwanymi przyciskami („Usuń" / „Anuluj"). Esc i zamknięcie znaczą „nie".</summary>
        /// <param name="danger">Czerwony przycisk i domyślnie „nie": działania, których nie da się cofnąć.</param>
        /// <param name="code">Tekst do porównania znak po znaku (odcisk klucza), pisany czcionką o stałej szerokości.</param>
        public static bool Ask(string text, string title, string yes, bool danger = false, string code = null,
            MessageBoxImage image = MessageBoxImage.Question, Window owner = null)
            => Run(new Dialog(text, title, MessageBoxButton.YesNo, image, danger ? MessageBoxResult.No : MessageBoxResult.Yes,
                yes, L("S.cancel"), danger, code), owner) == MessageBoxResult.Yes;

        /// <summary>Okno bez pokazywania modalnie; dla testu, który otwiera wszystkie okna.</summary>
        public static Window BuildForTest(string text, string title, MessageBoxButton buttons, MessageBoxImage image)
            => new Dialog(text, title, buttons, image, MessageBoxResult.None, "Tak", "Nie", danger: true, code: "SHA256:abc");

        private static string L(string key) => LocalizationManager.S(key);

        private static MessageBoxResult Run(Dialog dlg, Window owner)
        {
            // Właściciel musi być pokazany; bez niego okno staje na środku ekranu i ma pozycję na pasku zadań.
            owner ??= Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsLoaded)
                      ?? Application.Current?.MainWindow;
            if (owner != null && owner != dlg && owner.IsLoaded && owner.IsVisible)
            {
                dlg.Owner = owner;
                dlg.WindowStartupLocation = owner.WindowState == WindowState.Minimized ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
                dlg.Topmost = owner.Topmost;   // pełny ekran sesji jest „na wierzchu"
            }
            else dlg.ShowInTaskbar = true;
            dlg.ShowDialog();
            return dlg.Result;
        }

        private sealed class Dialog : Window
        {
            private readonly string _copy;

            public MessageBoxResult Result { get; private set; }

            public Dialog(string text, string title, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult def,
                string yes, string no, bool danger, string code)
            {
                Title = title;
                Width = 480;
                SizeToContent = SizeToContent.Height;
                WindowStyle = WindowStyle.None;
                AllowsTransparency = true;
                Background = Brushes.Transparent;
                ResizeMode = ResizeMode.NoResize;
                ShowInTaskbar = false;
                UseLayoutRounding = true;
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
                _copy = title + "\n\n" + text + (code == null ? "" : "\n\n" + code);

                var (symbol, color) = image switch
                {
                    MessageBoxImage.Error => (SymbolRegular.ErrorCircle24, "Danger"),
                    MessageBoxImage.Warning => (SymbolRegular.Warning24, "Idle"),
                    MessageBoxImage.Question => danger ? (SymbolRegular.Delete24, "Danger") : (SymbolRegular.QuestionCircle24, "Accent"),
                    _ => (SymbolRegular.Info24, "Accent")
                };
                var body = new StackPanel { Margin = new Thickness(24, 22, 24, 22) };
                body.Children.Add(new SymbolIcon
                {
                    Symbol = symbol, FontSize = 26, Foreground = Res(color), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12)
                });
                body.Children.Add(Text(title, "TextPrim", 17, FontWeights.SemiBold));
                var message = Text(text, "TextSec", 13, FontWeights.Normal);
                message.Margin = new Thickness(0, 8, 0, 0);
                message.LineHeight = 20;
                body.Children.Add(message);
                if (code != null)
                {
                    var c = Text(code, "TextPrim", 12, FontWeights.Normal);
                    c.FontFamily = TryFindResource("Mono") as FontFamily ?? new FontFamily("Consolas");
                    body.Children.Add(new Border
                    {
                        Background = Res("Elevated"), CornerRadius = Radii.Xs, Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 14, 0, 0), Child = c
                    });
                }

                var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 14, 24, 14) };
                bool hasNo = buttons == MessageBoxButton.YesNo || buttons == MessageBoxButton.YesNoCancel;
                bool hasCancel = buttons == MessageBoxButton.OKCancel || buttons == MessageBoxButton.YesNoCancel;
                var ok = hasNo ? MessageBoxResult.Yes : MessageBoxResult.OK;
                if (def == MessageBoxResult.None) def = ok;
                Result = hasCancel ? MessageBoxResult.Cancel : hasNo ? MessageBoxResult.No : MessageBoxResult.OK;   // Esc
                if (hasCancel) row.Children.Add(Button(L("S.cancel"), MessageBoxResult.Cancel, def, ControlAppearance.Secondary));
                if (hasNo) row.Children.Add(Button(no, MessageBoxResult.No, def, ControlAppearance.Secondary));
                row.Children.Add(Button(yes, ok, def, danger ? ControlAppearance.Danger : ControlAppearance.Primary));

                var footer = new Border { Background = Res("RailBg"), CornerRadius = new CornerRadius(0, 0, 11, 11), Child = row };
                var stack = new DockPanel();
                DockPanel.SetDock(footer, Dock.Bottom);
                stack.Children.Add(footer);
                stack.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 460, Focusable = false });

                Content = new Border
                {
                    Margin = new Thickness(24), CornerRadius = Radii.Md, Background = Res("Panel"), BorderBrush = Res("Border"),
                    BorderThickness = new Thickness(1), Effect = TryFindResource("ShadowLg") as System.Windows.Media.Effects.Effect, Child = stack
                };
                MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
                KeyDown += (_, e) =>
                {
                    if (e.Key == Key.Escape) Close();
                    else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)   // jak w systemowym MessageBox
                        try { Clipboard.SetText(_copy); } catch (System.Runtime.InteropServices.COMException) { }
                };
            }

            private Brush Res(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;

            private TextBlock Text(string text, string color, double size, FontWeight weight) => new TextBlock
            {
                Text = text, Foreground = Res(color), FontSize = size, FontWeight = weight, TextWrapping = TextWrapping.Wrap
            };

            private Wpf.Ui.Controls.Button Button(string text, MessageBoxResult result, MessageBoxResult def, ControlAppearance look)
            {
                var b = new Wpf.Ui.Controls.Button
                {
                    Content = text, Appearance = look, MinWidth = 100, Margin = new Thickness(8, 0, 0, 0), IsDefault = result == def,
                    HorizontalContentAlignment = HorizontalAlignment.Center
                };
                if (look == ControlAppearance.Danger && Res("Danger") is SolidColorBrush red)
                {
                    // Domyślna czerwień WPF-UI jest zbyt jasna na biały napis.
                    var fill = ColorMath.EnsureContrast(red.Color, Colors.White, 5);
                    b.Background = new SolidColorBrush(fill);
                    b.MouseOverBackground = new SolidColorBrush(ColorMath.Mix(fill, Colors.White, 0.12));
                }
                b.Click += (_, __) => { Result = result; Close(); };
                if (result == def) Loaded += (_, __) => b.Focus();
                return b;
            }
        }
    }
}
