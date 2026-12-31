using System;
using System.IO;
using System.IO.Compression;

namespace RdpManager.Core.Rfb
{
    /// <summary>
    /// Ciągły strumień zlib z protokołu RFB: serwer trzyma jeden strumień przez całe połączenie, a każdy prostokąt
    /// dokłada kolejny kawałek (sync flush). Czytamy zawsze dokładnie tyle, ile wynika z kodowania.
    /// </summary>
    internal sealed class RfbInflater : IDisposable
    {
        private readonly FeedStream _feed = new FeedStream();
        private readonly ZLibStream _zlib;
        private readonly byte[] _buf = new byte[32 * 1024];
        private int _pos, _len;

        public RfbInflater() => _zlib = new ZLibStream(_feed, CompressionMode.Decompress);

        public void Feed(byte[] data, int count) => _feed.Append(data, count);

        public byte ReadByte()
        {
            if (_pos == _len) Fill();
            return _buf[_pos++];
        }

        public void Read(byte[] dest, int offset, int count)
        {
            while (count > 0)
            {
                if (_pos == _len) Fill();
                int n = Math.Min(count, _len - _pos);
                Buffer.BlockCopy(_buf, _pos, dest, offset, n);
                _pos += n; offset += n; count -= n;
            }
        }

        private void Fill()
        {
            _pos = 0; _len = 0;
            try { _len = _zlib.Read(_buf, 0, _buf.Length); }
            catch (InvalidDataException ex) { throw new RfbException(RfbError.Protocol, "Uszkodzone dane skompresowane.", ex); }
            if (_len <= 0) throw new RfbException(RfbError.Protocol, "Za mało danych skompresowanych.");
        }

        public void Dispose() => _zlib.Dispose();

        // Bufor, który rośnie z kolejnymi kawałkami; pusty zwraca 0, a po dołożeniu danych czyta dalej.
        private sealed class FeedStream : Stream
        {
            private byte[] _data = Array.Empty<byte>();
            private int _start, _end;

            public void Append(byte[] src, int count)
            {
                int left = _end - _start;
                if (_data.Length < left + count)
                {
                    var bigger = new byte[Math.Max(left + count, _data.Length * 2)];
                    Buffer.BlockCopy(_data, _start, bigger, 0, left);
                    _data = bigger;
                }
                else if (_start > 0) Buffer.BlockCopy(_data, _start, _data, 0, left);
                _start = 0;
                Buffer.BlockCopy(src, 0, _data, left, count);
                _end = left + count;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = Math.Min(count, _end - _start);
                Buffer.BlockCopy(_data, _start, buffer, offset, n);
                _start += n;
                return n;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
