using System;

namespace RdpManager.Core.Rfb
{
    /// <summary>Dlaczego połączenie VNC się nie udało — widok pokazuje własny tekst dla każdego przypadku.</summary>
    public enum RfbError { Protocol, Auth, NoSupportedAuth, Refused, Network }

    public sealed class RfbException : Exception
    {
        public RfbError Error { get; }
        public RfbException(RfbError error, string message, Exception inner = null) : base(message, inner) => Error = error;
    }

    /// <summary>Obraz zdalnego ekranu: 32 bpp, 0x00RRGGBB, wiersz po wierszu bez dopełnienia.
    /// Zapis i odczyt <see cref="Pixels"/> tylko pod <see cref="SyncRoot"/>.</summary>
    public sealed class RfbFramebuffer
    {
        public int Width { get; }
        public int Height { get; }
        public int[] Pixels { get; }
        public object SyncRoot { get; } = new object();

        public RfbFramebuffer(int width, int height)
        {
            if (width < 1 || height < 1 || (long)width * height > 200_000_000)
                throw new RfbException(RfbError.Protocol, $"Nieprawidłowy rozmiar ekranu: {width}×{height}.");
            Width = width;
            Height = height;
            Pixels = new int[width * height];
        }
    }

    /// <summary>Kursor przysłany osobno od obrazu (0xAARRGGBB, alfa nieprzemnożona). Pusty, gdy serwer go ukrywa.</summary>
    public sealed class RfbCursor
    {
        public int Width { get; }
        public int Height { get; }
        public int HotX { get; }
        public int HotY { get; }
        public int[] Argb { get; }

        public RfbCursor(int width, int height, int hotX, int hotY, int[] argb)
        {
            Width = width; Height = height; HotX = hotX; HotY = hotY; Argb = argb;
        }

        /// <summary>Nic do pokazania (0×0 albo wszystko przezroczyste).</summary>
        public bool IsEmpty
        {
            get
            {
                foreach (int p in Argb) if ((p >>> 24) != 0) return false;
                return true;
            }
        }
    }

    public sealed class RfbRectEventArgs : EventArgs
    {
        public int X { get; }
        public int Y { get; }
        public int Width { get; }
        public int Height { get; }
        public RfbRectEventArgs(int x, int y, int w, int h) { X = x; Y = y; Width = w; Height = h; }
    }
}
