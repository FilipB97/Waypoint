using System;
using System.Collections.Generic;
using System.Text;

namespace RdpManager.Core
{
    /// <summary>
    /// Zamienia strumień terminala na zwykły tekst do pliku: usuwa kolory i sterowanie, a poprawki w wierszu (Backspace, strzałki,
    /// paski postępu) nanosi, zamiast je dopisywać. Programy pełnoekranowe (vim, htop) pomija, bo ich odświeżanie to nie tekst.
    /// Odpowiednik na Macu: TranscriptText.swift.
    /// </summary>
    public sealed class TranscriptText
    {
        private const int MaxLine = 16384;   // wiersz bez końca nie może rosnąć w pamięci
        private readonly Action<string> _line;
        private readonly string _fullScreenNote;
        private readonly StringBuilder _text = new StringBuilder();
        private readonly StringBuilder _args = new StringBuilder();
        private int _col, _row = -1;
        private bool _fullScreen;
        private State _state;

        private enum State { Text, Escape, Csi, Osc, OscEscape, Charset }

        /// <param name="line">Dostaje gotowe wiersze, bez znaku końca.</param>
        /// <param name="fullScreenNote">Wiersz wstawiany w miejscu programu pełnoekranowego.</param>
        public TranscriptText(Action<string> line, string fullScreenNote) { _line = line; _fullScreenNote = fullScreenNote; }

        public void Append(string chunk)
        {
            foreach (char c in chunk) Next(c);
        }

        /// <summary>Oddaje ostatni, niedokończony wiersz (koniec sesji).</summary>
        public void Finish()
        {
            if (_text.Length > 0) Flush();
        }

        private void Next(char c)
        {
            switch (_state)
            {
                case State.Text: Plain(c); return;
                case State.Escape:
                    _state = c == '[' ? State.Csi : c is ']' or 'P' or '_' or '^' or 'X' ? State.Osc : c is '(' or ')' or '*' or '+' or '#' or ' ' or '%' ? State.Charset : State.Text;
                    _args.Clear();
                    return;
                case State.Charset: _state = State.Text; return;   // jeden znak parametru
                case State.Csi:
                    if (c is >= '@' and <= '~') { _state = State.Text; Control(c, _args.ToString()); }
                    else if (c == '\x1b') _state = State.Escape;
                    else if (_args.Length < 64) _args.Append(c);
                    return;
                case State.Osc:   // tytuł okna, linki: do BEL albo ESC \
                    if (c == '\a') _state = State.Text;
                    else if (c == '\x1b') _state = State.OscEscape;
                    return;
                default: _state = c == '\\' ? State.Text : State.Osc; return;
            }
        }

        private void Plain(char c)
        {
            switch (c)
            {
                case '\x1b': _state = State.Escape; return;
                case '\n':
                    if (_fullScreen) return;
                    Flush();
                    if (_row > 0) _row++;
                    return;
                case '\r': _col = 0; return;
                case '\b': if (_col > 0) _col--; return;
                case '\t': MoveTo((_col / 8 + 1) * 8); return;
            }
            if (c < ' ' || c == '\x7f' || _fullScreen) return;
            Pad();
            if (_col < _text.Length) _text[_col] = c; else _text.Append(c);
            _col++;
            if (_text.Length >= MaxLine) Flush();
        }

        // Programy proszą o kolumnę 999, żeby stanąć przy prawej krawędzi; bez granicy dostalibyśmy tyle spacji.
        private void MoveTo(int col) => _col = Math.Clamp(col, 0, 300);

        // Kursor za końcem tekstu: spacje dopisujemy dopiero, gdy coś tam trafi.
        private void Pad() { if (_col > _text.Length) _text.Append(' ', _col - _text.Length); }

        private void Flush()
        {
            _line(_text.ToString().TrimEnd());
            _text.Clear();
            _col = 0;
        }

        private void Control(char cmd, string args)
        {
            if (args.StartsWith('?'))
            {
                // Osobny ekran programów pełnoekranowych.
                if (cmd is 'h' or 'l' && args is "?1049" or "?1047" or "?47")
                {
                    if (cmd == 'h' && !_fullScreen) { Finish(); _line(_fullScreenNote); }
                    _fullScreen = cmd == 'h';
                    _row = -1;
                }
                return;
            }
            if (_fullScreen) return;
            var n = Numbers(args);
            int first = n.Count > 0 && n[0] > 0 ? n[0] : 1;
            switch (cmd)
            {
                case 'C': MoveTo(_col + first); break;
                case 'D': MoveTo(_col - first); break;
                case 'G': case '`': MoveTo(first - 1); break;
                case 'H': case 'f':
                    // Windows (ConPTY) ustawia kursor współrzędnymi: ten sam wiersz to poprawka, inny to nowy wiersz.
                    if (first != _row && _text.Length > 0) Flush();
                    _row = first;
                    MoveTo((n.Count > 1 && n[1] > 0 ? n[1] : 1) - 1);
                    break;
                case 'A': case 'B': case 'E': case 'F': case 'd':
                    if (_text.Length > 0) Flush();
                    _row = -1;
                    break;
                case 'J': if (n.Count > 0 && n[0] >= 2) { Finish(); _row = -1; } else EraseToEnd(); break;
                case 'K':
                    if (n.Count == 0 || n[0] == 0) EraseToEnd();
                    else if (n[0] == 2) _text.Clear();
                    else for (int i = 0; i < Math.Min(_col + 1, _text.Length); i++) _text[i] = ' ';
                    break;
                case 'P': if (_col < _text.Length) _text.Remove(_col, Math.Min(first, _text.Length - _col)); break;
                case 'X': for (int i = _col; i < Math.Min(_col + first, _text.Length); i++) _text[i] = ' '; break;
                case '@': Pad(); _text.Insert(_col, " ", Math.Min(first, 512)); break;
            }
        }

        private void EraseToEnd() { if (_col < _text.Length) _text.Length = _col; }

        private static List<int> Numbers(string args)
        {
            var list = new List<int>();
            foreach (var part in args.Split(';')) list.Add(long.TryParse(part, out long v) ? (int)Math.Min(v, MaxLine) : 0);
            return list;
        }
    }
}
