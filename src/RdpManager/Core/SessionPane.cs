namespace RdpManager.Core
{
    /// <summary>Co widać w miejscu sesji.</summary>
    public enum SessionPane
    {
        /// <summary>Sama sesja.</summary>
        None,
        /// <summary>Formularz logowania.</summary>
        Login,
        /// <summary>„Łączenie z…".</summary>
        Connecting,
        /// <summary>Połączenie przerwane albo nieudane: powód i przyciski.</summary>
        Ended,
        /// <summary>Sesja zostaje na ekranie, a nad nią wąski pasek z powodem i „Połącz ponownie".</summary>
        Bar
    }

    public static class SessionPaneRule
    {
        /// <param name="askLogin">Karta czeka na login albo hasło (także „Połącz jako…" przy działającej sesji).</param>
        /// <param name="everConnected">Czy ta karta była już kiedyś połączona.</param>
        /// <param name="textual">Terminal albo pliki: po rozłączeniu wciąż jest tam coś do przeczytania.</param>
        /// <param name="ownProgress">Widok sam pokazuje łączenie (terminal, pliki, Glass).</param>
        public static SessionPane For(bool connected, bool connecting, bool askLogin, bool everConnected, bool textual, bool ownProgress)
        {
            if (askLogin) return SessionPane.Login;
            if (connected) return SessionPane.None;
            if (connecting) return ownProgress ? SessionPane.None : SessionPane.Connecting;
            return textual && everConnected ? SessionPane.Bar : SessionPane.Ended;
        }
    }
}
