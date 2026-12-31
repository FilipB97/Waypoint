namespace RdpManager.Core
{
    /// <summary>Wygląd wspólny dla stron w WebView2 (terminal, statystyki).</summary>
    public static class WebStyle
    {
        /// <summary>Cienki pasek przewijania na oba motywy. Domyślny Chromium jest biały także na ciemnym tle.</summary>
        public const string ScrollBar =
            "::-webkit-scrollbar{width:10px;height:10px}" +
            "::-webkit-scrollbar-track,::-webkit-scrollbar-corner{background:transparent}" +
            "::-webkit-scrollbar-thumb{background:rgba(140,144,160,.45);border:2px solid transparent;border-radius:6px;background-clip:padding-box}" +
            "::-webkit-scrollbar-thumb:hover{background-color:rgba(140,144,160,.75)}";
    }
}
