using System.Net.Http;
using Windows.Networking.Connectivity;

namespace Nimbus.Core;

/// <summary>
/// Windows decides whether a network is "online" by asking a fixed address. A campus network that holds the
/// connection until you sign in answers that question with a sign-in page instead — which is exactly what makes
/// the taskbar show "sign in to network". Hiding the taskbar hides that entry, so this asks the same question and
/// hands back the page to open.
/// </summary>
public static class PortalCheck
{
    private const string Probe = "http://www.msftconnecttest.com/connecttest.txt";
    public const string RedirectUrl = "http://www.msftconnecttest.com/redirect";   // the address that bounces to the sign-in page
    private const string Expected = "Microsoft Connect Test";                      // what the probe answers when the internet is really there

    /// <summary>True when the internet answers for itself; otherwise the page that is waiting to be filled in.</summary>
    public static async Task<(bool Online, string Page)> CheckAsync(int timeoutMs = 800)
    {
        try
        {
            // Ask Windows' own connectivity probe first so an already-online Wi-Fi menu pops up immediately
            // instead of waiting on an HTTP round trip.
            NetworkConnectivityLevel? level = null;
            try { level = NetworkInformation.GetInternetConnectionProfile()?.GetNetworkConnectivityLevel(); }
            catch { }

            if (level == NetworkConnectivityLevel.InternetAccess)
                return (true, null);

            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromMilliseconds(timeoutMs)
            };

            if (level != NetworkConnectivityLevel.ConstrainedInternetAccess)
            {
                try
                {
                    string text = await http.GetStringAsync(Probe).ConfigureAwait(false);
                    if (text.Trim() == Expected) return (true, null);
                }
                catch { }
            }

            // Not online or captive portal detected: the redirect either names the sign-in page outright or is the page itself.
            try
            {
                using var res = await http.GetAsync(RedirectUrl).ConfigureAwait(false);
                string page = res.Headers.Location?.ToString();
                if (!string.IsNullOrWhiteSpace(page)) return (false, page);
            }
            catch { }
            return (false, RedirectUrl);
        }
        catch { return (false, RedirectUrl); }
    }
}
