using System.Net.Http;

namespace Nimbus.Core;

/// <summary>
/// The HTTP side of iCal feeds: one client with a time limit and a size limit, and how a failed download is described.
/// Plain C# (no WPF) so the tests can link it and give the client a fake handler.
/// </summary>
public static class ICalDownload
{
    /// <summary>The largest calendar read. Real feeds are well under this; anything bigger is refused, not buffered.</summary>
    public const int MaxBytes = 10 * 1024 * 1024;

    /// <summary>English text (a Loc key) shown when a feed is over <see cref="MaxBytes"/>.</summary>
    public const string TooLargeMessage = "This calendar is larger than 10 MB.";

    public static HttpClient CreateClient(HttpMessageHandler handler = null)
    {
        var http = handler == null ? new HttpClient() : new HttpClient(handler);
        http.Timeout = TimeSpan.FromSeconds(25);
        // GetStringAsync stops reading and throws once a body passes this, whether or not the server sent a length.
        http.MaxResponseContentBufferSize = MaxBytes;
        return http;
    }

    /// <summary>True when the download failed because the calendar was bigger than <see cref="MaxBytes"/>.</summary>
    public static bool IsTooLarge(Exception ex) =>
        ex is HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded };
}
