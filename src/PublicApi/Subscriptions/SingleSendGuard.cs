using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class WriteResendBlockedException : Exception;

// The SDK rebuilds HttpRequestMessage for each attempt, so the counter belongs to
// the async operation rather than to the request message.
internal sealed class SingleSendGuard : DelegatingHandler
{
    private sealed class SendState { public int Count; }
    private static readonly AsyncLocal<SendState?> Current = new();

    public static IDisposable Begin()
    {
        var previous = Current.Value;
        Current.Value = new SendState();
        return new Scope(previous);
    }

    private sealed class Scope(SendState? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post)
        {
            var state = Current.Value;
            if (state == null || Interlocked.Increment(ref state.Count) != 1) throw new WriteResendBlockedException();
        }
        return base.SendAsync(request, cancellationToken);
    }
}
