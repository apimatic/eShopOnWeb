using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class WriteResendBlockedException : Exception { }

/// <summary>Prevents an SDK retry from sending a second write even if retry settings change.</summary>
internal sealed class BillingWriteGuard : DelegatingHandler
{
    private sealed class SendCount { public int Value; }
    private static readonly AsyncLocal<SendCount?> Current = new();

    public static IDisposable Begin()
    {
        var previous = Current.Value;
        Current.Value = new SendCount();
        return new Scope(() => Current.Value = previous);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
        {
            var count = Current.Value;
            if (count == null || Interlocked.Increment(ref count.Value) != 1) throw new WriteResendBlockedException();
        }
        return base.SendAsync(request, cancellationToken);
    }

    private sealed class Scope(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
