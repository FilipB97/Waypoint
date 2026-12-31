using System;
using System.Windows;
using System.Windows.Input;

namespace RdpManager.Core
{
    /// <summary>
    /// Wejście sesji VNC: keysymy X11 i pozycja myszy na pikselach ekranu zdalnego.
    /// Klawiatura działa jak w TightVNC: wpisany znak idzie jako keysym tego znaku ("A", "!"), a nie jako kod
    /// klawisza z osobnym Shiftem. Serwer macOS z kodem klawisza + Shift wpisywał inne znaki i odrzucał hasło.
    /// </summary>
    public static class VncInput
    {
        /// <summary>Keysym wpisanego znaku; null dla znaków sterujących (te idą jako klawisze specjalne)
        /// i połówek par surogatów (emoji nie mają keysymu).</summary>
        public static int? CharKeysym(char c)
        {
            if (c < 0x20 || c == 0x7F || char.IsSurrogate(c)) return null;
            if (c <= 0xFF) return c;           // Latin-1: keysym = kod znaku
            return 0x01000000 + c;             // Unicode poza Latin-1
        }

        /// <summary>Keysym klawisza specjalnego albo modyfikatora; null dla klawiszy, które dają znak.</summary>
        public static int? SpecialKeysym(Key key)
        {
            if (key >= Key.F1 && key <= Key.F12) return 0xFFBE + (key - Key.F1);
            return key switch
            {
                Key.Back => 0xFF08,
                Key.Tab => 0xFF09,
                Key.Enter => 0xFF0D,
                Key.Escape => 0xFF1B,
                Key.Home => 0xFF50,
                Key.Left => 0xFF51,
                Key.Up => 0xFF52,
                Key.Right => 0xFF53,
                Key.Down => 0xFF54,
                Key.PageUp => 0xFF55,
                Key.PageDown => 0xFF56,
                Key.End => 0xFF57,
                Key.Insert => 0xFF63,
                Key.Delete => 0xFFFF,
                Key.LeftShift => 0xFFE1,
                Key.RightShift => 0xFFE2,
                Key.LeftCtrl => 0xFFE3,
                Key.RightCtrl => 0xFFE4,
                Key.LeftAlt => 0xFFE9,
                Key.RightAlt => 0xFFEA,
                Key.LWin => 0xFFEB,            // Super: Command na Macu
                Key.RWin => 0xFFEC,
                _ => null
            };
        }

        /// <summary>Keysym litery lub cyfry w skrócie (Ctrl/Alt/Win + klawisz), gdy TextInput nie daje znaku.</summary>
        public static int? ShortcutKeysym(Key key)
        {
            if (key >= Key.A && key <= Key.Z) return 'a' + (key - Key.A);
            if (key >= Key.D0 && key <= Key.D9) return '0' + (key - Key.D0);
            return null;
        }

        /// <summary>Punkt na pokazanym obrazie → piksel ekranu zdalnego, przycięty do jego granic.</summary>
        public static (int X, int Y) ToRemote(double x, double y, double viewWidth, double viewHeight, int remoteWidth, int remoteHeight)
        {
            if (viewWidth <= 0 || viewHeight <= 0) return (0, 0);
            int rx = (int)(x * remoteWidth / viewWidth);
            int ry = (int)(y * remoteHeight / viewHeight);
            return (Math.Clamp(rx, 0, remoteWidth - 1), Math.Clamp(ry, 0, remoteHeight - 1));
        }

        /// <summary>Adres VNC widziany z serwera SSH. Ten sam komputer = pętla zwrotna, więc port VNC może być zamknięty na sieć.</summary>
        public static string TunnelTarget(string vncHost, string sshHost)
        {
            string h = (vncHost ?? "").Trim();
            return h.Equals((sshHost ?? "").Trim(), StringComparison.OrdinalIgnoreCase)
                || h.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : h;
        }

        /// <summary>Skala kursora: jak obraz, ale dłuższy bok zostaje między 24 a 128 punktami, żeby na mocno
        /// zmniejszonym ekranie Retina kursor nie znikał (te same granice ma Glass).</summary>
        public static double CursorScale(int width, int height, double imageScale, double dpi)
        {
            double size = Math.Max(1, Math.Max(width, height));
            return Math.Min(Math.Max(imageScale, 24 * dpi / size), 128 * dpi / size);
        }

        /// <summary>Maska przycisków RFB: lewy=1, środkowy=2, prawy=4.</summary>
        public static int ButtonMask(bool left, bool middle, bool right)
            => (left ? 1 : 0) | (middle ? 2 : 0) | (right ? 4 : 0);

        /// <summary>Przycisk RFB kółka myszy: w górę=8, w dół=16.</summary>
        public static int WheelButton(int delta) => delta > 0 ? 8 : 16;

        /// <summary>Najmniejszy prostokąt obejmujący oba (pusty się nie liczy).</summary>
        public static Int32Rect Union(Int32Rect a, Int32Rect b)
        {
            if (a.IsEmpty) return b;
            if (b.IsEmpty) return a;
            int left = Math.Min(a.X, b.X), top = Math.Min(a.Y, b.Y);
            int right = Math.Max(a.X + a.Width, b.X + b.Width), bottom = Math.Max(a.Y + a.Height, b.Y + b.Height);
            return new Int32Rect(left, top, right - left, bottom - top);
        }

        /// <summary>Część prostokąta mieszcząca się w ekranie width×height (pusty, gdy całkiem poza nim).</summary>
        public static Int32Rect Clip(Int32Rect r, int width, int height)
        {
            int left = Math.Max(r.X, 0), top = Math.Max(r.Y, 0);
            int right = Math.Min(r.X + r.Width, width), bottom = Math.Min(r.Y + r.Height, height);
            return right > left && bottom > top ? new Int32Rect(left, top, right - left, bottom - top) : Int32Rect.Empty;
        }
    }
}
