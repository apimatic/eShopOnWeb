using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Core.Response;

internal sealed class BinaryResponse : IResponse<BinaryContent>
{
    public static BinaryResponse Instance { get; } = new();

    private BinaryResponse()
    {
    }

    public HttpCompletionOption Completion => HttpCompletionOption.ResponseHeadersRead;

    public async ValueTask<BinaryContent> Map(ResponseContext context, CancellationToken cancellationToken)
    {
        var responseStream = await context.Response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return new BinaryContent
        {
            Stream = responseStream,
            FileName = context.Response.Content.Headers.ContentDisposition?.FileNameStar ??
                       context.Response.Content.Headers.ContentDisposition?.FileName,
            ContentType = context.Response.Content.Headers.ContentType ??
                          new MediaTypeHeaderValue("application/octet-stream")
        };
    }
}
