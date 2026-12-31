using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using RdpManager.Core;

namespace RdpManager
{
    /// <summary>
    /// Karta z podglądem Glass. Obraz, ostry tekst, kursor, dźwięk, schowek i pliki obsługuje strona Glass wystawiana
    /// przez zdalny komputer; Waypoint daje jej kartę, zapamiętany adres i token.
    /// Osobny katalog danych: zdalna strona nie dzieli przeglądarki z terminalami i pulpitem.
    /// </summary>
    public sealed class GlassView : Grid
    {
        private readonly WebView2 _web = new WebView2();
        private string _address = "";
        private bool _disposed;

        public GlassView()
        {
            _web.DefaultBackgroundColor = System.Drawing.Color.Black;
            Children.Add(_web);
        }

        /// <summary>Strona się wczytała.</summary>
        public event Action Opened;
        /// <summary>Strony nie da się pokazać (sieć, certyfikat, brak WebView2).</summary>
        public event Action<string> Failed;
        /// <summary>Strona weszła w pełny ekran albo z niego wyszła.</summary>
        public event Action<bool> FullscreenChanged;

        public async Task OpenAsync(string address, string url)
        {
            try
            {
                if (!_web.IsLoaded)
                {
                    var tcs = new TaskCompletionSource<bool>();
                    RoutedEventHandler h = null;
                    h = (s, e) => { _web.Loaded -= h; tcs.TrySetResult(true); };
                    _web.Loaded += h;
                    await tcs.Task;
                }
                if (_web.CoreWebView2 == null)
                {
                    var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(SettingsStore.Dir, "webview2-glass"));
                    if (_disposed) return;
                    await _web.EnsureCoreWebView2Async(env);
                    if (_disposed) return;
                    Wire(_web.CoreWebView2);
                }
                bool samePage = _address.Length > 0;
                _address = address;
                // Zmiana samego „#…" nie przeładowałaby strony, więc przy ponownym łączeniu przechodzimy przez pustą.
                if (samePage) _web.CoreWebView2.Navigate("about:blank");
                _web.CoreWebView2.Navigate(url);
            }
            catch (Exception ex)
            {
                if (!_disposed) Failed?.Invoke(ex.Message);
            }
        }

        private void Wire(CoreWebView2 core)
        {
            var s = core.Settings;
            s.AreDefaultContextMenusEnabled = false;      // prawy klik należy do zdalnego komputera
            s.AreBrowserAcceleratorKeysEnabled = false;   // Ctrl+R, Ctrl+F, F5… też
            s.IsStatusBarEnabled = false;
            s.IsZoomControlEnabled = false;
            s.AreDevToolsEnabled = false;
            s.IsPasswordAutosaveEnabled = false;

            core.NavigationCompleted += (o, e) =>
            {
                if (core.Source == "about:blank" || e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
                if (e.IsSuccess || e.HttpStatusCode > 0) Opened?.Invoke();
                else Failed?.Invoke(Describe(e.WebErrorStatus));
            };
            // Schowek działa bez pytania tylko dla strony tego komputera. O mikrofon i resztę pyta przeglądarka.
            core.PermissionRequested += (o, e) =>
            {
                if (e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead && GlassAddress.SameOrigin(e.Uri, _address))
                    e.State = CoreWebView2PermissionState.Allow;
            };
            // Okna samego Glass (drugi ekran) otwiera WebView2, a obce linki domyślna przeglądarka.
            core.NewWindowRequested += (o, e) =>
            {
                if (GlassAddress.SameOrigin(e.Uri, _address)) return;
                e.Handled = true;
                if (!e.IsUserInitiated || !UrlValidation.TryNormalizeWebUrl(e.Uri, out var uri)) return;
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
                catch { /* brak przeglądarki */ }
            };
            core.ContainsFullScreenElementChanged += (o, e) => FullscreenChanged?.Invoke(core.ContainsFullScreenElement);
            core.ProcessFailed += (o, e) =>
            {
                if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited
                    || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) Failed?.Invoke(L("S.glass.err.crash"));
            };
        }

        private static string Describe(CoreWebView2WebErrorStatus status)
        {
            switch (status)
            {
                case CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect:
                case CoreWebView2WebErrorStatus.CertificateExpired:
                case CoreWebView2WebErrorStatus.CertificateIsInvalid:
                case CoreWebView2WebErrorStatus.CertificateRevoked: return L("S.glass.err.cert");
                default: return string.Format(L("S.glass.err.net"), status);
            }
        }

        public void Reload() { try { _web.CoreWebView2?.Reload(); } catch { } }

        /// <summary>Kończy sesję: pusta strona zrywa połączenie z komputerem.</summary>
        public void Stop() { try { _web.CoreWebView2?.Navigate("about:blank"); } catch { } }

        /// <summary>Wyprowadza stronę z pełnego ekranu, gdy użytkownik wyszedł z niego paskiem Waypointa.</summary>
        public async void LeaveFullscreen()
        {
            try { await _web.CoreWebView2.ExecuteScriptAsync("document.fullscreenElement && document.exitFullscreen()"); } catch { }
        }

        public void FocusPage() { try { _web.Focus(); } catch { } }

        public void DisposeView()
        {
            _disposed = true;
            try { _web.Dispose(); } catch { }
        }

        private static string L(string key) => LocalizationManager.S(key);
    }
}
