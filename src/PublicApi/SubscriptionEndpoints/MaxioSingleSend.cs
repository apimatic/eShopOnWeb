using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

// SDK retries rebuild HttpRequestMessage, so the guard belongs to the logical write scope.
internal sealed class MaxioSingleSend : IDisposable
{
    private static readonly AsyncLocal<MaxioSingleSend?> Scope = new();
    private readonly MaxioSingleSend? _previous;
    private int _sent;

    public MaxioSingleSend()
    {
        _previous = Scope.Value;
        Scope.Value = this;
    }

    public void Dispose() => Scope.Value = _previous;

    internal sealed class Handler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get &&
                (Scope.Value is not { } write || Interlocked.Exchange(ref write._sent, 1) != 0))
                throw new SendRefusedException();
            return base.SendAsync(request, cancellationToken);
        }
    }

    internal sealed class SendRefusedException : Exception { }
}
