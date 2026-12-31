using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32.SafeHandles;
using RdpManager.Core.Rfb;

namespace RdpManager
{
    /// <summary>Kursor Windows z kształtu przysłanego przez serwer VNC, w skali pokazywanego obrazu.</summary>
    internal static class VncCursor
    {
        /// <summary>null, gdy kursora nie da się zrobić — widok zostaje wtedy przy strzałce.</summary>
        public static Cursor Create(RfbCursor c, double scale)
        {
            if (c == null || c.IsEmpty) return null;
            try
            {
                int w = Math.Max(1, (int)Math.Round(c.Width * scale)), h = Math.Max(1, (int)Math.Round(c.Height * scale));
                using var src = new Bitmap(c.Width, c.Height, PixelFormat.Format32bppArgb);
                var data = src.LockBits(new Rectangle(0, 0, c.Width, c.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                for (int row = 0; row < c.Height; row++) Marshal.Copy(c.Argb, row * c.Width, data.Scan0 + row * data.Stride, c.Width);
                src.UnlockBits(data);

                using var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(dst))
                {
                    g.InterpolationMode = w == c.Width && h == c.Height ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(src, new Rectangle(0, 0, w, h));
                }

                IntPtr icon = dst.GetHicon();
                var info = new ICONINFO();
                try
                {
                    if (!GetIconInfo(icon, ref info)) return null;
                    info.fIcon = false;   // kursor, nie ikona: liczy się punkt zaczepienia
                    info.xHotspot = Math.Clamp((int)(c.HotX * scale), 0, w - 1);
                    info.yHotspot = Math.Clamp((int)(c.HotY * scale), 0, h - 1);
                    IntPtr cursor = CreateIconIndirect(ref info);
                    return cursor == IntPtr.Zero ? null : CursorInteropHelper.Create(new CursorHandle(cursor));
                }
                finally
                {
                    if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
                    if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);
                    DestroyIcon(icon);
                }
            }
            catch (Exception ex) when (ex is ExternalException || ex is ArgumentException) { return null; }
        }

        private sealed class CursorHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public CursorHandle(IntPtr h) : base(true) => SetHandle(h);
            protected override bool ReleaseHandle() => DestroyIcon(handle);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ICONINFO
        {
            [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
            public int xHotspot, yHotspot;
            public IntPtr hbmMask, hbmColor;
        }

        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetIconInfo(IntPtr icon, ref ICONINFO info);
        [DllImport("user32.dll")] private static extern IntPtr CreateIconIndirect(ref ICONINFO info);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyIcon(IntPtr icon);
        [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr obj);
    }
}
