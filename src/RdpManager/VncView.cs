using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RdpManager.Core;
using RdpManager.Core.Rfb;

namespace RdpManager
{
    /// <summary>
    /// Widok sesji VNC w WPF: obraz, kursor, mysz, klawiatura i schowek. Protokół jest w <see cref="RfbClient"/>.
    /// Spec: docs/specs/vnc-wpf-view.md i docs/specs/mac-remote.md.
    /// </summary>
    public sealed class VncView : Border
    {
        // Modyfikatory inne niż Shift: puszczane na czas znaku z AltGr (Ctrl+Alt), żeby serwer nie dostał skrótu.
        private static readonly HashSet<int> NonShiftModifiers = new HashSet<int> { 0xFFE3, 0xFFE4, 0xFFE9, 0xFFEA, 0xFFEB, 0xFFEC };

        private readonly Image _image = new Image { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        private readonly ScrollViewer _scroll;
        private readonly DispatcherTimer _idle;
        private readonly HashSet<int> _keysDown = new HashSet<int>();
        private readonly object _dirtyLock = new object();
        private Int32Rect _dirty = Int32Rect.Empty;
        private bool _flushQueued;
        private int _wheelDelta;
        private WriteableBitmap _bitmap;
        private RfbClient _client;
        private RfbCursor _cursor;
        private double _cursorScale;
        private bool _actualSize;
        private bool _drawFailed;
        private int _burst;
        private uint _clipSeq;

        /// <summary>Rysowanie się nie udało (raz, do następnego udanego) — bez tego sesja wyglądała na zawieszoną.</summary>
        public event Action<Exception> DrawFailed;

        /// <summary>Wspólny schowek tekstowy z tą sesją.</summary>
        public bool ShareClipboard { get; set; } = true;

        public VncView()
        {
            Background = Brushes.Black;
            Focusable = true;
            FocusVisualStyle = null;
            UseLayoutRounding = true;
            _scroll = new ScrollViewer { Focusable = false, Content = _image, Background = Brushes.Black };
            Child = _scroll;
            _idle = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
            _idle.Tick += (s, e) => { _idle.Stop(); _burst = 0; ApplyScaling(); };
            _image.SizeChanged += (s, e) => { ApplyScaling(); ApplyCursor(); };
            ApplyMode();

            _image.MouseDown += (s, e) => { Focus(); _image.CaptureMouse(); SendPointer(e, 0); e.Handled = true; };
            _image.MouseUp += (s, e) =>
            {
                SendPointer(e, 0);
                if (VncInput.ButtonMask(e.LeftButton == MouseButtonState.Pressed, e.MiddleButton == MouseButtonState.Pressed,
                                        e.RightButton == MouseButtonState.Pressed) == 0)
                    _image.ReleaseMouseCapture();
                e.Handled = true;
            };
            _image.MouseMove += (s, e) => SendPointer(e, 0);
            _image.MouseWheel += (s, e) =>
            {
                // Touchpad i płynne kółka dają małe kroki: sumujemy je i wysyłamy ząbek co pełne 120.
                _wheelDelta += e.Delta;
                while (Math.Abs(_wheelDelta) >= 120)
                {
                    int wheel = VncInput.WheelButton(_wheelDelta);
                    SendPointer(e, wheel);   // ząbek kółka = wciśnięcie i puszczenie przycisku 4/5
                    SendPointer(e, 0);
                    _wheelDelta -= Math.Sign(_wheelDelta) * 120;
                }
                e.Handled = true;
            };
        }

        /// <summary>Klient protokołu. Ustawienie null odłącza widok od zamykanego połączenia.</summary>
        public RfbClient Client
        {
            get => _client;
            set
            {
                if (_client != null)
                {
                    ReleaseKeys();
                    _client.FramebufferChanged -= OnFramebufferChanged;
                    _client.CursorChanged -= OnCursorChanged;
                    _client.ClipboardReceived -= OnClipboardReceived;
                }
                _client = value;
                _cursor = null;
                ApplyCursor();
                _clipSeq = 0;
                _drawFailed = false;
                if (_client != null)
                {
                    _client.FramebufferChanged += OnFramebufferChanged;
                    _client.CursorChanged += OnCursorChanged;
                    _client.ClipboardReceived += OnClipboardReceived;
                }
            }
        }

        // ---------- wielkość i ostrość ----------

        /// <summary>true = piksel w piksel (najostrzejszy tekst, przy większym ekranie zdalnym z przewijaniem),
        /// false = cały ekran dopasowany do okna.</summary>
        public bool ActualSize
        {
            get => _actualSize;
            set { _actualSize = value; ApplyMode(); }
        }

        private double Dpi => VisualTreeHelper.GetDpi(this).DpiScaleX;

        private void ApplyMode()
        {
            var bars = _actualSize ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            _scroll.HorizontalScrollBarVisibility = bars;
            _scroll.VerticalScrollBarVisibility = bars;
            if (_actualSize && _bitmap != null)
            {
                _image.Stretch = Stretch.Fill;
                _image.Width = _bitmap.PixelWidth / Dpi;
                _image.Height = _bitmap.PixelHeight / Dpi;
            }
            else
            {
                _image.Stretch = Stretch.Uniform;
                _image.Width = _image.Height = double.NaN;
            }
            ApplyScaling();
            ApplyCursor();
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            ApplyMode();
        }

        // Piksele ekranu lokalnego na jeden zdalny.
        private double ImageScale => _bitmap == null || _image.ActualWidth <= 0 ? 1 : _image.ActualWidth * Dpi / _bitmap.PixelWidth;

        // Skala 1:1 bez wygładzania. Zmniejszony ekran Retina: gdy obraz stoi, dokładne (wolniejsze) skalowanie, dzięki
        // któremu tekst jest ostry; w ruchu szybkie. Kilka drobnych zmian (migający kursor) nie przełącza trybu.
        private void ApplyScaling()
        {
            var mode = Math.Abs(ImageScale - 1) < 0.002 ? BitmapScalingMode.NearestNeighbor
                     : _burst >= 5 ? BitmapScalingMode.Linear : BitmapScalingMode.HighQuality;
            if (RenderOptions.GetBitmapScalingMode(_image) != mode) RenderOptions.SetBitmapScalingMode(_image, mode);
        }

        // ---------- kursor ----------

        private void OnCursorChanged(object sender, RfbCursor cursor)
            => Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (!ReferenceEquals(sender, _client)) return;
                _cursor = cursor;
                _cursorScale = 0;
                ApplyCursor();
            }));

        private void ApplyCursor()
        {
            if (_cursor == null || _cursor.IsEmpty) { _image.Cursor = Cursors.Arrow; _cursorScale = 0; return; }
            double scale = VncInput.CursorScale(_cursor.Width, _cursor.Height, ImageScale, Dpi);
            if (Math.Abs(scale - _cursorScale) < 0.01) return;
            _cursorScale = scale;
            _image.Cursor = VncCursor.Create(_cursor, scale) ?? Cursors.Arrow;
        }

        // ---------- schowek ----------

        // Schowek wysyłamy, gdy sesja dostaje fokus, a nie przy każdej zmianie w Windows.
        private void SendClipboard()
        {
            if (!ShareClipboard || _client == null || !_client.IsConnected) return;
            uint seq = GetClipboardSequenceNumber();
            if (seq == _clipSeq) return;
            _clipSeq = seq;
            try { if (Clipboard.ContainsText()) _client.SendClipboard(Clipboard.GetText()); }
            catch (ExternalException) { _clipSeq = 0; }   // zajęty przez inny program: spróbujemy przy następnym fokusie
        }

        private void OnClipboardReceived(object sender, string text)
            => Dispatcher.BeginInvoke(new Action(() =>
            {
                // Tylko widoczna sesja: karta w tle nie podmienia schowka.
                if (!ShareClipboard || !ReferenceEquals(sender, _client) || !IsVisible) return;
                try
                {
                    Clipboard.SetDataObject(text, true);
                    _clipSeq = GetClipboardSequenceNumber();   // nie odsyłaj tego samego
                }
                catch (ExternalException) { /* zajęty przez inny program */ }
            }));

        [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();

        /// <summary>Po połączeniu: fokus i schowek (widok mógł mieć fokus już wcześniej).</summary>
        public void Activate()
        {
            Focus();
            SendClipboard();
        }

        protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnGotKeyboardFocus(e);
            SendClipboard();
        }

        // ---------- obraz ----------

        // Wątek sieciowy: sumuje zmienione obszary i kolejkuje najwyżej jedno kopiowanie naraz. Priorytet Background
        // (niższy niż wejście): przy ciągłych zmianach ekranu mysz i klawiatura nie czekają za obrazem.
        private void OnFramebufferChanged(object sender, RfbRectEventArgs e)
        {
            lock (_dirtyLock)
            {
                _dirty = VncInput.Union(_dirty, new Int32Rect(e.X, e.Y, e.Width, e.Height));
                if (_flushQueued) return;
                _flushQueued = true;
            }
            Dispatcher.BeginInvoke(new Action(Flush), DispatcherPriority.Background);
        }

        private void Flush()
        {
            Int32Rect dirty;
            lock (_dirtyLock)
            {
                dirty = _dirty;
                _dirty = Int32Rect.Empty;
                _flushQueued = false;
            }
            var fb = _client?.Framebuffer;
            if (fb == null) return;
            try
            {
                Draw(fb, dirty);
                _drawFailed = false;
            }
            catch (Exception ex)
            {
                _bitmap = null;   // następna klatka zacznie od nowej bitmapy
                if (_drawFailed) return;
                _drawFailed = true;
                DrawFailed?.Invoke(ex);
                _client?.Refresh();
            }
        }

        private void Draw(RfbFramebuffer fb, Int32Rect dirty)
        {
            bool resized = false;
            lock (fb.SyncRoot)
            {
                if (_bitmap == null || _bitmap.PixelWidth != fb.Width || _bitmap.PixelHeight != fb.Height)
                {
                    // 32 bpp little-endian, R<<16 G<<8 B, czyli Bgr32.
                    _bitmap = new WriteableBitmap(fb.Width, fb.Height, 96, 96, PixelFormats.Bgr32, null);
                    _image.Source = _bitmap;
                    dirty = new Int32Rect(0, 0, fb.Width, fb.Height);
                    resized = true;
                }
                dirty = VncInput.Clip(dirty, fb.Width, fb.Height);
                if (!dirty.IsEmpty) _bitmap.WritePixels(dirty, fb.Pixels, fb.Width * 4, dirty.X, dirty.Y);
            }
            if (resized) { ApplyMode(); return; }
            _burst++;
            if (_burst == 5) ApplyScaling();
            _idle.Stop();
            _idle.Start();
        }

        // ---------- mysz ----------

        private void SendPointer(MouseEventArgs e, int extraButtons)
        {
            if (_client == null || _bitmap == null) return;
            var p = e.GetPosition(_image);
            var (x, y) = VncInput.ToRemote(p.X, p.Y, _image.ActualWidth, _image.ActualHeight, _bitmap.PixelWidth, _bitmap.PixelHeight);
            int buttons = VncInput.ButtonMask(e.LeftButton == MouseButtonState.Pressed, e.MiddleButton == MouseButtonState.Pressed,
                                              e.RightButton == MouseButtonState.Pressed);
            try { _client.SendPointerEvent(x, y, buttons | extraButtons); } catch { /* połączenie właśnie się zamyka */ }
        }

        // ---------- klawiatura ----------

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            if (_client == null) return;
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            int? keysym = VncInput.SpecialKeysym(key);
            if (keysym == null && ShortcutModifierHeld()) keysym = VncInput.ShortcutKeysym(key);
            if (keysym == null) return;   // zwykły znak przyjdzie w TextInput
            SendKey(keysym.Value, true);
            e.Handled = true;             // Tab, strzałki i Alt nie przesuwają fokusu ani nie otwierają menu
        }

        protected override void OnPreviewKeyUp(KeyEventArgs e)
        {
            base.OnPreviewKeyUp(e);
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            int? keysym = VncInput.SpecialKeysym(key) ?? VncInput.ShortcutKeysym(key);
            if (keysym == null || !_keysDown.Contains(keysym.Value)) return;
            SendKey(keysym.Value, false);
            e.Handled = true;
        }

        protected override void OnPreviewTextInput(TextCompositionEventArgs e)
        {
            base.OnPreviewTextInput(e);
            if (_client == null) return;
            // AltGr (Ctrl+Alt) daje znak, a nie skrót: puść modyfikatory na czas znaku. Poza AltGr (np. Ctrl+Spacja) zostają.
            var held = AltGrHeld() ? _keysDown.Where(NonShiftModifiers.Contains).ToList() : new List<int>();
            foreach (int m in held) SendKey(m, false);
            foreach (char c in e.Text)
            {
                int? keysym = VncInput.CharKeysym(c);
                if (keysym == null) continue;
                SendKey(keysym.Value, true);
                SendKey(keysym.Value, false);
            }
            foreach (int m in held) SendKey(m, true);
            e.Handled = true;
        }

        protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnLostKeyboardFocus(e);
            ReleaseKeys();
        }

        private static bool AltGrHeld()
            => (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == (ModifierKeys.Control | ModifierKeys.Alt);

        // Ctrl, Alt albo Win bez AltGr (AltGr = Ctrl+Alt i daje znak przez TextInput).
        private static bool ShortcutModifierHeld()
            => !AltGrHeld() && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0;

        private void ReleaseKeys()
        {
            foreach (int keysym in _keysDown.ToList()) SendKey(keysym, false);
        }

        private void SendKey(int keysym, bool pressed)
        {
            if (pressed) _keysDown.Add(keysym); else _keysDown.Remove(keysym);
            try { _client?.SendKeyEvent(keysym, pressed); } catch { /* połączenie właśnie się zamyka */ }
        }
    }
}
