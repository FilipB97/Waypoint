namespace RdpManager.Core
{
    /// <summary>
    /// Czy kod rozłączenia RDP (discReason z OnDisconnected) oznacza odrzucone poświadczenia. Tylko wtedy
    /// „Połącz ponownie" pyta o hasło — serwer niedostępny w trakcie restartu, przekroczony czas itp.
    /// to błędy sieci i ponowne łączenie ma użyć zapisanego hasła bez pytania (#284).
    /// </summary>
    public static class RdpLogonFailure
    {
        /// <summary>Komputer w ogóle nie odpowiedział (516), nie ma takiej nazwy (260) albo minął czas (264): login nie ma tu nic do rzeczy.</summary>
        public static bool IsNetworkError(int discReason) => discReason is 516 or 260 or 264;

        /// <summary>Rozszerzony powód: ktoś rozłączył (11) albo wylogował (12) sesję po tamtej stronie, np. przez „Wyloguj" w menu Start.
        /// To zwykły koniec pracy, a opis z kontrolki brzmi „wystąpił błąd wewnętrzny".</summary>
        public static bool EndedOnServer(long extended) => extended is 11 or 12;

        public static bool IsCredentialError(int discReason) => discReason switch
        {
            0x807 => true,    // 2055: błędna nazwa użytkownika lub hasło
            0xA07 => true,    // 2567: brak takiego konta
            0xB07 => true,    // 2823: konto wyłączone
            0xC07 => true,    // 3079: ograniczenia konta
            0xD07 => true,    // 3335: konto zablokowane
            0xE07 => true,    // 3591: konto wygasło
            0xF07 => true,    // 3847: hasło wygasło
            0x1207 => true,   // 4615: trzeba zmienić hasło
            _ => false,
        };
    }
}
