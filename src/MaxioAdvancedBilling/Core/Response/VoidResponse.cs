using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Core.Response;

public sealed class VoidResponse : IResponse<VoidResponse>
{
    public static VoidResponse Instance { get; } = new();

    private VoidResponse() { }

    HttpCompletionOption IResponse<VoidResponse>.Completion => HttpCompletionOption.ResponseContentRead;

    ValueTask<VoidResponse> IResponse<VoidResponse>.Map(ResponseContext context, CancellationToken cancellationToken)
    {
        // No body to read, but this response still owns the HttpResponseMessage and disposes it.
        context.Response.Dispose();
        return new ValueTask<VoidResponse>(Instance);
    }
}
