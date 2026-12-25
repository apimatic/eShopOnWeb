using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SingleBillingSendHandler : DelegatingHandler
{
    private sealed class SendState { public int Count; }
    private static readonly AsyncLocal<SendState?> Current = new();

    internal static async Task<T> OnceAsync<T>(Func<Task<T>> operation)
    {
        var previous = Current.Value;
        Current.Value = new SendState();
        try { return await operation(); }
        finally { Current.Value = previous; }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get &&
            (Current.Value is not { } state || Interlocked.Increment(ref state.Count) != 1))
            throw new BillingSendBlockedException();
        return base.SendAsync(request, cancellationToken);
    }
}

internal sealed class BillingSendBlockedException : Exception;
