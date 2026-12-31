using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace RdpManager.Core.Rfb
{
    /// <summary>
    /// Klient protokołu RFB (VNC, RFC 6143) dla widoku <c>VncView</c>. Zastąpił RemoteViewing 1.1.0, bo tamta
    /// biblioteka nie prosi o kursor, po zmianie rozdzielczości nie prosi o pełny obraz (sesja zostawała na starej
    /// klatce), ogranicza się do 15 klatek/s i nie zna ZRLE.
    ///
    /// Zdarzenia przychodzą z wątku sieciowego. Wysyłanie nigdy nie blokuje wołającego: komunikaty idą przez kolejkę,
    /// a zaległe ruchy myszy są zastępowane najnowszym.
    /// Spec: docs/specs/mac-remote.md.
    /// </summary>
    public sealed class RfbClient : IDisposable
    {
        private const int EncRaw = 0, EncCopyRect = 1, EncHextile = 5, EncZlib = 6, EncZrle = 16;
        private const int EncDesktopSize = -223, EncLastRect = -224, EncCursor = -239, EncExtDesktopSize = -308, EncCursorAlpha = -314;

        // Kolejność = preferencja serwera. ZRLE jest bezstratne, więc tekst zostaje ostry.
        internal int[] Encodings =
        {
            EncZrle, EncZlib, EncHextile, EncCopyRect, EncRaw,
            EncCursorAlpha, EncCursor, EncExtDesktopSize, EncDesktopSize, EncLastRect, RfbClipboard.Encoding
        };

        /// <summary>Po ilu ms ciszy (mimo wejścia użytkownika) sprawdzamy, czy serwer jeszcze przysyła obraz.</summary>
        internal int ProbeAfterMs = 2000;
        /// <summary>Ile ms czekamy na odpowiedź na sprawdzenie, zanim uznamy obraz za zatrzymany.</summary>
        internal int StallAfterMs = 4000;
        private const int ProbeEveryMs = 10000;

        private readonly object _sendLock = new object();
        private readonly LinkedList<(byte[] Data, int MoveButtons)> _sendQueue = new LinkedList<(byte[], int)>();
        private TcpClient _tcp;
        private Stream _stream;
        private volatile bool _closed;
        private volatile bool _connected;
        private Timer _watchdog;
        private RfbInflater _zrle, _zlib;
        private byte[] _scratch = Array.Empty<byte>();
        private readonly int[] _tile = new int[64 * 64];
        private readonly int[] _palette = new int[128];
        private bool _extendedClipboard;
        private string _localClipboard;
        private long _lastUpdate, _lastInput, _lastProbe;
        private bool _stalled;
        private volatile bool _receiving;   // trwa odbiór klatki (na wolnym łączu bywa długi), więc serwer żyje

        private IDisposable _transport;

        /// <summary>Tunel, którym idzie to połączenie. Zamykany razem z nim, także gdy klient był już zamknięty.</summary>
        public void AttachTransport(IDisposable transport)
        {
            Interlocked.Exchange(ref _transport, transport);
            if (_closed) ReleaseTransport();
        }

        // W tle, bo zamykanie SSH potrafi chwilę czekać, a Close bywa wołane z wątku UI.
        private void ReleaseTransport()
        {
            var t = Interlocked.Exchange(ref _transport, null);
            if (t != null) System.Threading.Tasks.Task.Run(() => { try { t.Dispose(); } catch { } });
        }

        public RfbFramebuffer Framebuffer { get; private set; }
        public string DesktopName { get; private set; } = "";
        public bool IsConnected => _connected;

        /// <summary>Zmienił się fragment obrazu (współrzędne ekranu zdalnego).</summary>
        public event EventHandler<RfbRectEventArgs> FramebufferChanged;
        public event EventHandler<RfbCursor> CursorChanged;
        /// <summary>Tekst skopiowany na zdalnym komputerze.</summary>
        public event EventHandler<string> ClipboardReceived;
        /// <summary>true = serwer przestał przysyłać obraz mimo próśb; false = obraz wrócił.</summary>
        public event EventHandler<bool> StalledChanged;
        /// <summary>Koniec połączenia, które się udało. Wyjątek albo null, gdy zamknęliśmy je sami.</summary>
        public event EventHandler<Exception> Closed;

        // ---------- łączenie ----------

        /// <summary>Łączy i uwierzytelnia (blokuje — wołać w tle). Błąd = <see cref="RfbException"/>.</summary>
        public void Connect(string host, int port, string password)
        {
            var tcp = new TcpClient { NoDelay = true };   // bez NoDelay klawisze i mysz czekałyby na potwierdzenia
            _tcp = tcp;
            try
            {
                if (_closed) throw new ObjectDisposedException(nameof(RfbClient));
                if (!tcp.ConnectAsync(host, port).Wait(15000))
                    throw new RfbException(RfbError.Network, "Przekroczony czas łączenia.");
                tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                tcp.ReceiveTimeout = 20000;   // tylko na czas uzgadniania
                var stream = tcp.GetStream();
                Connect(new BufferedStream(stream, 64 * 1024), stream, password, () => tcp.ReceiveTimeout = 0);
            }
            catch (AggregateException ex)
            {
                Close();
                throw new RfbException(RfbError.Network, ex.GetBaseException().Message, ex);
            }
            catch { Close(); throw; }
        }

        /// <summary>Łączy po gotowym strumieniu (testy). Osobny strumień zapisu, bo BufferedStream nie zapisuje i czyta naraz.</summary>
        internal void Connect(Stream input, Stream output, string password, Action handshakeDone = null)
        {
            _stream = input;
            try
            {
                Handshake(output, password);
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException)
            {
                throw new RfbException(RfbError.Network, ex.Message, ex);
            }
            handshakeDone?.Invoke();
            if (_closed) throw new RfbException(RfbError.Network, "Połączenie przerwane.");

            _zrle = new RfbInflater();
            _zlib = new RfbInflater();
            _lastUpdate = Environment.TickCount64;
            _connected = true;
            new Thread(() => SendLoop(output)) { IsBackground = true, Name = "VNC wysyłanie" }.Start();
            RequestUpdate(false);
        }

        /// <summary>Zaczyna odbierać obraz. Osobno od Connect, żeby wołający zdążył podpiąć zdarzenia i stan.</summary>
        public void Start()
        {
            new Thread(ReceiveLoop) { IsBackground = true, Name = "VNC odbiór" }.Start();
            _watchdog = new Timer(_ => CheckStall(), null, 500, 500);
        }

        private void Handshake(Stream output, string password)
        {
            void Send(params byte[] b) => output.Write(b, 0, b.Length);

            string banner = Encoding.ASCII.GetString(ReadBytes(12));
            if (!banner.StartsWith("RFB ", StringComparison.Ordinal) || !int.TryParse(banner.AsSpan(8, 3), out int minor)
                || !int.TryParse(banner.AsSpan(4, 3), out int major))
                throw new RfbException(RfbError.Protocol, "To nie jest serwer VNC.");
            // macOS przedstawia się jako 003.889, RealVNC jako 4.x/5.x: rozmawiamy z nimi po 3.8.
            int ver = major > 3 || minor >= 8 ? 8 : minor == 7 ? 7 : 3;
            Send(Encoding.ASCII.GetBytes($"RFB 003.00{ver}\n"));

            int type;
            if (ver == 3)
            {
                type = (int)ReadU32();
                if (type == 0) throw new RfbException(RfbError.Refused, ReadText());
            }
            else
            {
                int n = ReadU8();
                if (n == 0) throw new RfbException(RfbError.Refused, ReadText());
                byte[] offered = ReadBytes(n);
                type = Array.IndexOf(offered, (byte)1) >= 0 ? 1 : Array.IndexOf(offered, (byte)2) >= 0 ? 2 : 0;
                if (type != 0) Send((byte)type);
            }
            if (type == 2) Send(RfbAuth.Response(ReadBytes(16), password));
            else if (type != 1) throw new RfbException(RfbError.NoSupportedAuth, "Serwer nie oferuje logowania hasłem VNC.");

            if (type == 2 || ver == 8)
            {
                uint result = ReadU32();
                if (result != 0)
                    throw new RfbException(type == 2 ? RfbError.Auth : RfbError.Refused, ver == 8 ? ReadText() : "Hasło odrzucone.");
            }

            Send(1);   // sesja współdzielona: nie rozłączaj innych
            int w = ReadU16(), h = ReadU16();
            ReadBytes(16);   // format serwera — i tak narzucamy własny
            DesktopName = ReadText();
            Framebuffer = new RfbFramebuffer(w, h);

            // 32 bpp, 24 bity koloru, little-endian, R<<16 G<<8 B — to samo co Bgr32 w WPF.
            Send(0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0);
            var enc = new byte[4 + Encodings.Length * 4];
            enc[0] = 2;
            BinaryPrimitives.WriteUInt16BigEndian(enc.AsSpan(2), (ushort)Encodings.Length);
            for (int i = 0; i < Encodings.Length; i++) BinaryPrimitives.WriteInt32BigEndian(enc.AsSpan(4 + i * 4), Encodings[i]);
            Send(enc);
            output.Flush();
        }

        /// <summary>Zamyka połączenie. Bezpieczne wielokrotnie i z każdego wątku.</summary>
        public void Close()
        {
            _closed = true;
            _connected = false;
            try { _watchdog?.Dispose(); } catch { }
            try { _tcp?.Close(); } catch { }
            try { _stream?.Dispose(); } catch { }
            lock (_sendLock) { _sendQueue.Clear(); Monitor.PulseAll(_sendLock); }
            ReleaseTransport();
        }

        public void Dispose() => Close();

        // ---------- wysyłanie ----------

        public void SendKeyEvent(int keysym, bool pressed)
        {
            var m = new byte[8];
            m[0] = 4;
            m[1] = (byte)(pressed ? 1 : 0);
            BinaryPrimitives.WriteInt32BigEndian(m.AsSpan(4), keysym);
            if (pressed) Volatile.Write(ref _lastInput, Environment.TickCount64);
            Enqueue(m);
        }

        /// <summary>Pozycja i przyciski myszy (1 lewy, 2 środkowy, 4 prawy, 8/16 kółko).</summary>
        public void SendPointerEvent(int x, int y, int buttons)
        {
            var m = new byte[6];
            m[0] = 5;
            m[1] = (byte)buttons;
            BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(2), (ushort)x);
            BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(4), (ushort)y);
            if (buttons != 0) Volatile.Write(ref _lastInput, Environment.TickCount64);
            Enqueue(m, buttons);
        }

        /// <summary>Prosi o cały ekran od nowa (przycisk „Odśwież").</summary>
        public void Refresh() => RequestUpdate(false);

        /// <summary>Tekst ze schowka Windows. Przy rozszerzonym schowku tylko ogłaszamy, że jest; serwer sam go pobiera.</summary>
        public void SendClipboard(string text)
        {
            if (string.IsNullOrEmpty(text) || !_connected) return;
            Volatile.Write(ref _localClipboard, text);
            if (Volatile.Read(ref _extendedClipboard)) SendExtended(RfbClipboard.Notify | RfbClipboard.Text, Array.Empty<byte>());
            else
            {
                byte[] data = RfbClipboard.EncodePlain(text);
                if (data.Length > RfbClipboard.MaxBytes) return;
                var m = new byte[8 + data.Length];
                m[0] = 6;
                BinaryPrimitives.WriteInt32BigEndian(m.AsSpan(4), data.Length);
                data.CopyTo(m, 8);
                Enqueue(m);
            }
        }

        private void SendExtended(uint flags, byte[] payload)
        {
            var m = new byte[12 + payload.Length];
            m[0] = 6;
            BinaryPrimitives.WriteInt32BigEndian(m.AsSpan(4), -(4 + payload.Length));   // ujemna długość = format rozszerzony
            BinaryPrimitives.WriteUInt32BigEndian(m.AsSpan(8), flags);
            payload.CopyTo(m, 12);
            Enqueue(m);
        }

        private void RequestUpdate(bool incremental)
        {
            var fb = Framebuffer;
            RequestUpdate(incremental, fb.Width, fb.Height);
        }

        private void RequestUpdate(bool incremental, int w, int h)
        {
            var m = new byte[10];
            m[0] = 3;
            m[1] = (byte)(incremental ? 1 : 0);
            BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(6), (ushort)w);
            BinaryPrimitives.WriteUInt16BigEndian(m.AsSpan(8), (ushort)h);
            Enqueue(m);
        }

        private void Enqueue(byte[] data, int moveButtons = -1)
        {
            if (!_connected) return;
            lock (_sendLock)
            {
                // Dwa zaległe ruchy z tymi samymi przyciskami = wystarczy ostatni. Zmiana przycisku nigdy nie ginie.
                var last = _sendQueue.Last;
                if (moveButtons >= 0 && last != null && last.Value.MoveButtons == moveButtons
                    && last.Previous?.Value.MoveButtons == moveButtons) _sendQueue.RemoveLast();
                _sendQueue.AddLast((data, moveButtons));
                Monitor.Pulse(_sendLock);
            }
        }

        private void SendLoop(Stream output)
        {
            try
            {
                while (true)
                {
                    byte[] data;
                    lock (_sendLock)
                    {
                        while (_sendQueue.Count == 0) { if (_closed) return; Monitor.Wait(_sendLock); }
                        data = _sendQueue.First.Value.Data;
                        _sendQueue.RemoveFirst();
                    }
                    output.Write(data, 0, data.Length);
                    output.Flush();
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException)
            {
                try { _tcp?.Close(); } catch { }   // wątek odbioru zobaczy koniec i zgłosi Closed
            }
        }

        // ---------- pilnowanie, czy obraz żyje ----------

        // Serwer milczy, gdy nic się nie zmienia, i to jest w porządku. Gdy jednak użytkownik klika lub pisze, a obraz
        // stoi, prosimy o mały fragment bezwarunkowo: na to zdrowy serwer musi odpowiedzieć.
        private void CheckStall()
        {
            if (!_connected || _receiving) return;
            long now = Environment.TickCount64, update = Volatile.Read(ref _lastUpdate), input = Volatile.Read(ref _lastInput);
            if (_lastProbe > update)
            {
                if (now - _lastProbe >= StallAfterMs && !_stalled)
                {
                    _stalled = true;
                    Raise(() => StalledChanged?.Invoke(this, true));
                    RequestUpdate(false);
                }
                else if (_stalled && now - _lastProbe >= ProbeEveryMs) { _lastProbe = now; RequestUpdate(false); }
                return;
            }
            if (input > update && now - update >= ProbeAfterMs && now - input >= ProbeAfterMs / 2 && now - _lastProbe >= ProbeEveryMs)
            {
                _lastProbe = now;
                var fb = Framebuffer;
                RequestUpdate(false, Math.Min(16, fb.Width), Math.Min(16, fb.Height));
            }
        }

        // Błąd w obsłudze zdarzenia po stronie widoku nie może zerwać połączenia.
        private static void Raise(Action a) { try { a(); } catch { } }

        // ---------- odbiór ----------

        private void ReceiveLoop()
        {
            Exception error = null;
            try
            {
                while (true)
                {
                    int type = ReadU8();
                    switch (type)
                    {
                        case 0: HandleUpdate(); break;
                        case 1:   // paleta kolorów: nie dotyczy trybu 32 bpp
                            ReadBytes(3);
                            Skip(ReadU16() * 6);
                            break;
                        case 2: break;   // dzwonek
                        case 3: HandleClipboard(); break;
                        default: throw new RfbException(RfbError.Protocol, "Nieznany komunikat serwera: " + type + ".");
                    }
                }
            }
            catch (Exception ex) { error = ex; }

            bool byUser = _closed;
            Close();
            _zrle.Dispose();
            _zlib.Dispose();
            Raise(() => Closed?.Invoke(this, byUser ? null : error));
        }

        private void HandleUpdate()
        {
            _receiving = true;
            ReadU8();
            int count = ReadU16();
            bool resized = false;
            for (int i = 0; i < count; i++)
            {
                int x = ReadU16(), y = ReadU16(), w = ReadU16(), h = ReadU16(), enc = ReadI32();
                switch (enc)
                {
                    case EncLastRect: i = count; continue;
                    case EncDesktopSize: resized |= Resize(w, h); continue;
                    case EncExtDesktopSize:
                        int screens = ReadU8();
                        ReadBytes(3);
                        Skip(screens * 16);
                        // y ≠ 0 to odmowa zmiany rozmiaru, o którą i tak nie prosimy.
                        if (y == 0) resized |= Resize(w, h);
                        continue;
                    case EncCursor: ReadCursor(x, y, w, h); continue;
                    case EncCursorAlpha: ReadCursorAlpha(x, y, w, h); continue;
                }

                var fb = Framebuffer;
                if (x + w > fb.Width || y + h > fb.Height)
                    throw new RfbException(RfbError.Protocol, $"Fragment {w}×{h} w ({x},{y}) poza ekranem {fb.Width}×{fb.Height}.");
                if (w > 0 && h > 0) DecodeRect(fb, x, y, w, h, enc);
                else if (enc == EncCopyRect) ReadBytes(4);
                else if (enc == EncZlib || enc == EncZrle) Skip(ReadLength());
                if (w > 0 && h > 0) Raise(() => FramebufferChanged?.Invoke(this, new RfbRectEventArgs(x, y, w, h)));
            }

            Volatile.Write(ref _lastUpdate, Environment.TickCount64);
            _receiving = false;
            if (_stalled) { _stalled = false; Raise(() => StalledChanged?.Invoke(this, false)); }
            // Prośba dopiero po rozkodowaniu, już z nowym rozmiarem; po zmianie rozdzielczości o CAŁY obraz.
            RequestUpdate(!resized);
        }

        private bool Resize(int w, int h)
        {
            if (w == Framebuffer.Width && h == Framebuffer.Height) return false;
            Framebuffer = new RfbFramebuffer(w, h);
            Raise(() => FramebufferChanged?.Invoke(this, new RfbRectEventArgs(0, 0, w, h)));
            return true;
        }

        private void DecodeRect(RfbFramebuffer fb, int x, int y, int w, int h, int enc)
        {
            switch (enc)
            {
                case EncRaw:
                    for (int row = 0; row < h; row++)
                    {
                        ReadScratch(w * 4);
                        lock (fb.SyncRoot) Buffer.BlockCopy(_scratch, 0, fb.Pixels, ((y + row) * fb.Width + x) * 4, w * 4);
                    }
                    break;
                case EncCopyRect: CopyRect(fb, x, y, w, h, ReadU16(), ReadU16()); break;
                case EncHextile: Hextile(fb, x, y, w, h); break;
                case EncZlib:
                    FeedInflater(_zlib);
                    EnsureScratch(w * 4);
                    for (int row = 0; row < h; row++)
                    {
                        _zlib.Read(_scratch, 0, w * 4);
                        lock (fb.SyncRoot) Buffer.BlockCopy(_scratch, 0, fb.Pixels, ((y + row) * fb.Width + x) * 4, w * 4);
                    }
                    break;
                case EncZrle: Zrle(fb, x, y, w, h); break;
                default: throw new RfbException(RfbError.Protocol, "Nieobsługiwane kodowanie obrazu: " + enc + ".");
            }
        }

        private static void CopyRect(RfbFramebuffer fb, int x, int y, int w, int h, int sx, int sy)
        {
            if (sx + w > fb.Width || sy + h > fb.Height) throw new RfbException(RfbError.Protocol, "Kopiowanie spoza ekranu.");
            lock (fb.SyncRoot)
            {
                for (int i = 0; i < h; i++)
                {
                    int row = sy < y ? h - 1 - i : i;   // w dół kopiujemy od końca, żeby nie nadpisać źródła
                    Array.Copy(fb.Pixels, (sy + row) * fb.Width + sx, fb.Pixels, (y + row) * fb.Width + x, w);
                }
            }
        }

        private void PutTile(RfbFramebuffer fb, int x, int y, int w, int h)
        {
            lock (fb.SyncRoot)
                for (int row = 0; row < h; row++) Array.Copy(_tile, row * w, fb.Pixels, (y + row) * fb.Width + x, w);
        }

        private void Hextile(RfbFramebuffer fb, int x, int y, int w, int h)
        {
            int bg = 0, fg = 0;
            for (int ty = 0; ty < h; ty += 16)
                for (int tx = 0; tx < w; tx += 16)
                {
                    int tw = Math.Min(16, w - tx), th = Math.Min(16, h - ty), sub = ReadU8();
                    if ((sub & 1) != 0)
                    {
                        ReadScratch(tw * th * 4);
                        Buffer.BlockCopy(_scratch, 0, _tile, 0, tw * th * 4);
                    }
                    else
                    {
                        if ((sub & 2) != 0) bg = ReadPixel();
                        if ((sub & 4) != 0) fg = ReadPixel();
                        Array.Fill(_tile, bg, 0, tw * th);
                        int n = (sub & 8) != 0 ? ReadU8() : 0;
                        for (int i = 0; i < n; i++)
                        {
                            int color = (sub & 16) != 0 ? ReadPixel() : fg;
                            int xy = ReadU8(), wh = ReadU8();
                            int rx = xy >> 4, ry = xy & 15, rw = (wh >> 4) + 1, rh = (wh & 15) + 1;
                            if (rx + rw > tw || ry + rh > th) throw new RfbException(RfbError.Protocol, "Błędny kafelek Hextile.");
                            for (int row = 0; row < rh; row++) Array.Fill(_tile, color, (ry + row) * tw + rx, rw);
                        }
                    }
                    PutTile(fb, x + tx, y + ty, tw, th);
                }
        }

        private void Zrle(RfbFramebuffer fb, int x, int y, int w, int h)
        {
            FeedInflater(_zrle);
            for (int ty = 0; ty < h; ty += 64)
                for (int tx = 0; tx < w; tx += 64)
                {
                    int tw = Math.Min(64, w - tx), th = Math.Min(64, h - ty), size = tw * th;
                    int sub = _zrle.ReadByte();
                    bool rle = (sub & 128) != 0;
                    int colors = sub & 127;
                    if (rle ? colors == 1 : colors > 16) throw new RfbException(RfbError.Protocol, "Błędny kafelek ZRLE.");
                    for (int i = 0; i < colors; i++) _palette[i] = ReadCPixel();

                    if (!rle && colors == 0)
                    {
                        EnsureScratch(size * 3);
                        _zrle.Read(_scratch, 0, size * 3);
                        for (int i = 0, p = 0; i < size; i++, p += 3)
                            _tile[i] = _scratch[p] | _scratch[p + 1] << 8 | _scratch[p + 2] << 16;
                    }
                    else if (!rle && colors == 1) Array.Fill(_tile, _palette[0], 0, size);
                    else if (!rle)
                    {
                        int bits = colors == 2 ? 1 : colors <= 4 ? 2 : 4, mask = (1 << bits) - 1;
                        for (int row = 0, i = 0; row < th; row++)
                        {
                            int left = 0, b = 0;   // każdy wiersz zaczyna się od nowego bajtu
                            for (int col = 0; col < tw; col++)
                            {
                                if (left == 0) { b = _zrle.ReadByte(); left = 8; }
                                left -= bits;
                                _tile[i++] = _palette[(b >> left) & mask];
                            }
                        }
                    }
                    else
                    {
                        for (int i = 0; i < size;)
                        {
                            int color, run = 1;
                            if (colors == 0) { color = ReadCPixel(); run = ReadRun(); }
                            else
                            {
                                int index = _zrle.ReadByte();
                                color = _palette[index & 127];
                                if ((index & 128) != 0) run = ReadRun();
                            }
                            if (run > size - i) throw new RfbException(RfbError.Protocol, "Błędny kafelek ZRLE.");
                            Array.Fill(_tile, color, i, run);
                            i += run;
                        }
                    }
                    PutTile(fb, x + tx, y + ty, tw, th);
                }
        }

        private int ReadCPixel() => _zrle.ReadByte() | _zrle.ReadByte() << 8 | _zrle.ReadByte() << 16;

        private int ReadRun()
        {
            int run = 1, b;
            do { b = _zrle.ReadByte(); run += b; } while (b == 255 && run <= 64 * 64);
            return run;
        }

        private void FeedInflater(RfbInflater inflater)
        {
            int n = ReadLength();
            ReadScratch(n);
            inflater.Feed(_scratch, n);
        }

        // ---------- kursor ----------

        private void ReadCursor(int hotX, int hotY, int w, int h)
        {
            CheckCursor(w, h);
            byte[] px = ReadBytes(w * h * 4), mask = ReadBytes((w + 7) / 8 * h);
            var argb = new int[w * h];
            for (int row = 0; row < h; row++)
                for (int col = 0; col < w; col++)
                {
                    if ((mask[row * ((w + 7) / 8) + col / 8] & (0x80 >> (col % 8))) == 0) continue;
                    int i = row * w + col;
                    argb[i] = unchecked((int)0xFF000000) | px[i * 4] | px[i * 4 + 1] << 8 | px[i * 4 + 2] << 16;
                }
            Raise(() => CursorChanged?.Invoke(this, new RfbCursor(w, h, hotX, hotY, argb)));
        }

        // Kursor z alfą: zawsze RGBA z kolorem przemnożonym przez alfę, tu tylko w kodowaniu Raw.
        private void ReadCursorAlpha(int hotX, int hotY, int w, int h)
        {
            CheckCursor(w, h);
            int enc = ReadI32();
            if (enc != EncRaw) throw new RfbException(RfbError.Protocol, "Nieobsługiwane kodowanie kursora: " + enc + ".");
            byte[] px = ReadBytes(w * h * 4);
            var argb = new int[w * h];
            for (int i = 0; i < argb.Length; i++)
            {
                int a = px[i * 4 + 3];
                if (a == 0) continue;
                int Un(int c) => Math.Min(255, (c * 255 + a / 2) / a);
                argb[i] = a << 24 | Un(px[i * 4]) << 16 | Un(px[i * 4 + 1]) << 8 | Un(px[i * 4 + 2]);
            }
            Raise(() => CursorChanged?.Invoke(this, new RfbCursor(w, h, hotX, hotY, argb)));
        }

        private static void CheckCursor(int w, int h)
        {
            if (w > 2048 || h > 2048) throw new RfbException(RfbError.Protocol, $"Nieprawidłowy kursor: {w}×{h}.");
        }

        // ---------- schowek ----------

        private void HandleClipboard()
        {
            ReadBytes(3);
            int len = ReadI32();
            if (len >= 0)
            {
                if (len > RfbClipboard.MaxBytes) { Skip(len); return; }
                string text = RfbClipboard.DecodePlain(ReadBytes(len));
                if (text.Length > 0) Raise(() => ClipboardReceived?.Invoke(this, text));
                return;
            }
            long size = -(long)len;
            if (size < 4) throw new RfbException(RfbError.Protocol, "Błędny komunikat schowka.");
            if (size > RfbClipboard.MaxBytes) { Skip(size); return; }
            byte[] data = ReadBytes((int)size);
            uint flags = BinaryPrimitives.ReadUInt32BigEndian(data);
            if ((flags & RfbClipboard.Caps) != 0)
            {
                Volatile.Write(ref _extendedClipboard, true);
                // Nasze możliwości: sam tekst; rozmiar 0 = nie przysyłaj bez pytania, tylko daj znać.
                SendExtended(RfbClipboard.Caps | RfbClipboard.Request | RfbClipboard.Notify | RfbClipboard.Provide | RfbClipboard.Text, new byte[4]);
                if (Volatile.Read(ref _localClipboard) != null) SendExtended(RfbClipboard.Notify | RfbClipboard.Text, Array.Empty<byte>());
            }
            else if ((flags & RfbClipboard.Text) == 0) return;
            else if ((flags & RfbClipboard.Notify) != 0) SendExtended(RfbClipboard.Request | RfbClipboard.Text, Array.Empty<byte>());
            else if ((flags & RfbClipboard.Request) != 0)
            {
                string local = Volatile.Read(ref _localClipboard);
                if (local != null) SendExtended(RfbClipboard.Provide | RfbClipboard.Text, RfbClipboard.EncodeProvide(local));
            }
            else if ((flags & RfbClipboard.Provide) != 0)
            {
                string text;
                try { text = RfbClipboard.DecodeProvide(data, 4); }
                catch (Exception ex) when (ex is InvalidDataException || ex is EndOfStreamException) { return; }
                if (!string.IsNullOrEmpty(text)) Raise(() => ClipboardReceived?.Invoke(this, text));
            }
        }

        // ---------- odczyt ----------

        private void EnsureScratch(int n) { if (_scratch.Length < n) _scratch = new byte[Math.Max(n, 64 * 1024)]; }

        private void ReadScratch(int n) { EnsureScratch(n); _stream.ReadExactly(_scratch, 0, n); }

        private byte[] ReadBytes(int n) { var b = new byte[n]; _stream.ReadExactly(b, 0, n); return b; }

        private void Skip(long n) { while (n > 0) { int k = (int)Math.Min(n, 32 * 1024); ReadScratch(k); n -= k; } }

        private int ReadU8()
        {
            int b = _stream.ReadByte();
            return b >= 0 ? b : throw new EndOfStreamException("Serwer zamknął połączenie.");
        }

        private int ReadU16() => ReadU8() << 8 | ReadU8();
        private int ReadI32() => ReadU16() << 16 | ReadU16();
        private uint ReadU32() => (uint)ReadI32();
        private int ReadPixel() => ReadU8() | ReadU8() << 8 | ReadU8() << 16 | (ReadU8() & 0);   // czwarty bajt jest pusty

        private int ReadLength()
        {
            uint n = ReadU32();
            if (n > 256 * 1024 * 1024) throw new RfbException(RfbError.Protocol, "Za duży fragment obrazu.");
            return (int)n;
        }

        private string ReadText()
        {
            uint n = ReadU32();
            if (n > 1024 * 1024) throw new RfbException(RfbError.Protocol, "Za długi tekst od serwera.");
            return Encoding.UTF8.GetString(ReadBytes((int)n));
        }
    }
}
