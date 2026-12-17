using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RdpManager.Core;
using RemoteViewing.Vnc;

namespace RdpManager
{
    /// <summary>
    /// Widok sesji VNC w WPF. Z RemoteViewing bierze tylko protokół (<see cref="VncClient"/>): obraz, mysz
    /// i klawiaturę obsługuje sam. Kontrolka WinForms z biblioteki przerysowywała cały obraz w GDI+ przy każdej
    /// zmianie i wysyłała kody klawiszy zamiast znaków, przez co laguje i hasło na macOS było odrzucane.
    /// Spec: docs/specs/vnc-wpf-view.md.
    /// </summary>
    public sealed class VncView : Border
    {
        // Modyfikatory inne niż Shift: puszczane na czas znaku z AltGr (Ctrl+Alt), żeby serwer nie dostał skrótu.
        private static readonly HashSet<int> NonShiftModifiers = new HashSet<int> { 0xFFE3, 0xFFE4, 0xFFE9, 0xFFEA, 0xFFEB, 0xFFEC };

        private readonly Image _image = new Image { Stretch = Stretch.Uniform };
        private readonly HashSet<int> _keysDown = new HashSet<int>();
        private readonly object _dirtyLock = new object();
        private Int32Rect _dirty = Int32Rect.Empty;
        private bool _flushQueued;
        private int _wheelDelta;
        private WriteableBitmap _bitmap;
        private VncClient _client;

        public VncView()
        {
            Background = Brushes.Black;
            Focusable = true;
            FocusVisualStyle = null;
            RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.Linear);
            Child = _image;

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
        public VncClient Client
        {
            get => _client;
            set
            {
                if (_client != null)
                {
                    ReleaseKeys();
                    _client.FramebufferChanged -= OnFramebufferChanged;
                }
                _client = value;
                if (_client != null) _client.FramebufferChanged += OnFramebufferChanged;
            }
        }

        // ---------- obraz ----------

        // Wątek sieciowy: sumuje zmienione obszary i kolejkuje najwyżej jedno kopiowanie naraz. Priorytet Background
        // (niższy niż wejście): przy ciągłych zmianach ekranu mysz i klawiatura nie czekają za obrazem.
        private void OnFramebufferChanged(object sender, FramebufferChangedEventArgs e)
        {
            lock (_dirtyLock)
            {
                for (int i = 0; i < e.RectangleCount; i++)
                {
                    var r = e.GetRectangle(i);
                    _dirty = VncInput.Union(_dirty, new Int32Rect(r.X, r.Y, r.Width, r.Height));
                }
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

            lock (fb.SyncRoot)
            {
                if (_bitmap == null || _bitmap.PixelWidth != fb.Width || _bitmap.PixelHeight != fb.Height)
                {
                    // Bufor RemoteViewing: 32 bpp little-endian, R<<16 G<<8 B, czyli Bgr32.
                    _bitmap = new WriteableBitmap(fb.Width, fb.Height, 96, 96, PixelFormats.Bgr32, null);
                    _image.Source = _bitmap;
                    dirty = new Int32Rect(0, 0, fb.Width, fb.Height);
                }
                dirty = VncInput.Clip(dirty, fb.Width, fb.Height);
                if (!dirty.IsEmpty) _bitmap.WritePixels(dirty, fb.GetPixels(), fb.Width * 4, dirty.X, dirty.Y);
            }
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
