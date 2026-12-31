using System;
using System.Windows;

namespace RdpManager.Core
{
    /// <summary>Gdzie aktywna karta nosi akcent.</summary>
    public enum TabMark
    {
        /// <summary>Nigdzie: aktywną kartę wyróżnia samo wypełnienie i obrys (styl domyślny).</summary>
        None,
        /// <summary>Kreska nad kartą (styl blokowy).</summary>
        Top,
        /// <summary>Pionowy pasek przy lewej krawędzi, jak w panelu bocznym.</summary>
        Left
    }

    /// <summary>Styl kart z ustawień. Wartości zapisywane w settings.json jako tekst.</summary>
    public enum TabStyle
    {
        /// <summary>Karta z zaokrągloną górą, zrośnięta z treścią pod spodem.</summary>
        Default,
        /// <summary>Bez zaokrągleń, karty stykają się bokami, akcent u góry.</summary>
        Block,
        /// <summary>Karta pływająca w pasku, akcent to pionowy pasek po lewej.</summary>
        Marker
    }

    /// <summary>
    /// Wymiary kart w pasku tytułu. Wyliczone TUTAJ, a nie w TabStripController, bo tylko tu da się je
    /// sprawdzić testem. Wysokość karty wynika z wysokości paska, więc zmiana stylu nie przesuwa sesji.
    /// </summary>
    public sealed class TabMetrics
    {
        /// <summary>Wysokość paska tytułu, w którym stoją karty (przed zoomem UI).</summary>
        public double StripHeight { get; private set; }
        /// <summary>Wysokość karty.</summary>
        public double TabHeight { get; private set; }
        /// <summary>Czy karta stoi na dolnej krawędzi paska; inaczej jest wyśrodkowana.</summary>
        public bool AtBottom { get; private set; }
        public CornerRadius Corners { get; private set; }
        /// <summary>Grubość obrysu. W stylu blokowym tylko prawa krawędź, bo to separator.</summary>
        public Thickness Border { get; private set; }
        /// <summary>Czy obrys widać też na nieaktywnych kartach (separator stylu blokowego).</summary>
        public bool BorderAlways { get; private set; }
        /// <summary>Wewnętrzny margines treści karty.</summary>
        public Thickness Padding { get; private set; }
        /// <summary>Odstęp do sąsiedniej karty.</summary>
        public double Gap { get; private set; }
        public TabMark Mark { get; private set; }
        public double MarkSize { get; private set; }
        /// <summary>Bez ikony protokołu: sam znacznik stanu i nazwa.</summary>
        public bool HideIcon { get; private set; }

        /// <summary>Najdłuższa nazwa na karcie; reszta jest w podpowiedzi. Bez tego jedna karta zjadałaby pasek.</summary>
        public const double NameMaxWidth = 190;
        /// <summary>Przyciski systemowe WPF-UI mają 30 px i nie skalują się z zoomem.</summary>
        public const double StripMin = 32;

        /// <summary>Bok przycisków akcji na pasku.</summary>
        public double ButtonSize => HideIcon ? 26 : 30;

        public static TabStyle Parse(string value)
        {
            if (string.Equals(value, "Block", StringComparison.OrdinalIgnoreCase)) return TabStyle.Block;
            if (string.Equals(value, "Marker", StringComparison.OrdinalIgnoreCase)) return TabStyle.Marker;
            return TabStyle.Default;
        }

        /// <param name="minimal">Styl listy „Minimalistyczny" albo „Gęsty": bez ikony, ciaśniej.</param>
        /// <param name="focus">Tryb skupienia: styl blokowy schodzi do najniższego paska.</param>
        public static TabMetrics For(TabStyle style, bool minimal, bool focus)
        {
            bool compact = minimal || (style == TabStyle.Block && focus);
            double strip = compact ? StripMin : 40;
            var m = new TabMetrics { StripHeight = strip, HideIcon = compact, Padding = new Thickness(12, 0, 6, 0) };
            switch (style)
            {
                case TabStyle.Block:
                    m.TabHeight = strip;
                    m.Border = new Thickness(0, 0, 1, 0);
                    m.BorderAlways = true;
                    m.Mark = TabMark.Top;
                    m.MarkSize = 3;   // 2 px na samej krawędzi okna było za cienkie
                    break;
                case TabStyle.Marker:
                    m.TabHeight = strip - 8;
                    m.Corners = new CornerRadius(8);
                    m.Border = new Thickness(1);
                    m.Gap = 4;
                    m.Mark = TabMark.Left;
                    m.MarkSize = 3;
                    break;
                default:
                    m.TabHeight = strip - 5;
                    m.AtBottom = true;
                    m.Corners = new CornerRadius(8, 8, 0, 0);
                    m.Border = new Thickness(1, 1, 1, 0);   // bez dolnej krawędzi: karta zrasta się z treścią
                    m.Gap = 2;
                    break;
            }
            return m;
        }
    }
}
