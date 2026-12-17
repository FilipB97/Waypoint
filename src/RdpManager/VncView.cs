using RemoteViewing.Windows.Forms;

namespace RdpManager
{
    /// <summary>
    /// Kontrolka sesji VNC (RemoteViewing) z ustawieniami widoku.
    /// Zoom: obraz dopasowany do okna z zachowaniem proporcji, wyśrodkowany i wygładzony, a pozycja myszy
    /// przeliczana na ekran zdalny. Domyślny AutoSize rysował obraz 1:1 od lewego górnego rogu i ucinał resztę.
    /// AllowRemoteCursor = false: kursor Windows zostaje widoczny. Biblioteka nie obsługuje kursora wysyłanego
    /// osobno przez serwer, a macOS nie rysuje go w obrazie, więc z ukrytym kursorem lokalnym nie było go wcale.
    /// </summary>
    public static class VncView
    {
        public static VncControl Create() => new VncControl
        {
            AllowInput = true,
            AllowRemoteCursor = false,
            SizeMode = VncControlSizeMode.Zoom,
            Dock = System.Windows.Forms.DockStyle.Fill
        };
    }
}
