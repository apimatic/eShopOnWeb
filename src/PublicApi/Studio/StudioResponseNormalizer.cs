using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio writes "no date" as the year-1 sentinel <c>0001-01-01T00:00:00</c> (for example on a class's last-modified
/// time once it has bookings). The SDK cannot read that as a date and would fail the whole, successful, answer, which
/// for a booking or cancellation would look like an unknown outcome. The sentinel means "unset", so it is read as null.
/// Nothing else in the answer is touched.
/// </summary>
public sealed class StudioResponseNormalizer : DelegatingHandler
{
    private static readonly Regex Sentinel = new("\"0001-01-01T00:00:00(\\.0+)?(Z)?\"", RegexOptions.Compiled);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        var content = response.Content;
        if (content?.Headers.ContentType?.MediaType?.EndsWith("json") != true)
            return response;

        var text = await content.ReadAsStringAsync(cancellationToken);
        if (!text.Contains("\"0001-01-01T"))
            return response;

        var fixedText = Sentinel.Replace(text, "null");
        var replacement = new StringContent(fixedText, System.Text.Encoding.UTF8, content.Headers.ContentType.MediaType);
        response.Content = replacement;
        return response;
    }
}
