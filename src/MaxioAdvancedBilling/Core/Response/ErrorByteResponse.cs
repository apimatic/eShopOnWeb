using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Core.Response;

internal sealed class ErrorByteResponse : IResponse<ErrorByteContent>
{
    public static ErrorByteResponse Instance { get; } = new();

    private ErrorByteResponse()
    {
    }

    public HttpCompletionOption Completion => HttpCompletionOption.ResponseContentRead;

    public async ValueTask<ErrorByteContent> Map(ResponseContext context, CancellationToken cancellationToken)
    {
        using (context.Response)
        {
            var bytes = await context.Response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return new ErrorByteContent
            {
                Bytes = bytes,
                FileName = context.Response.Content.Headers.ContentDisposition?.FileNameStar ??
                           context.Response.Content.Headers.ContentDisposition?.FileName,
                ContentType = context.Response.Content.Headers.ContentType
            };
        }
    }
}
