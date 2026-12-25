using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioWriteOnceHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post)
        {
            if (MaxioWriteScope.IsReplay())
            {
                throw new MaxioWriteReplayException();
            }

            MaxioWriteScope.MarkFirstSend();
        }

        return base.SendAsync(request, cancellationToken);
    }
}

internal sealed class MaxioWriteReplayException : Exception
{
    public MaxioWriteReplayException()
        : base("A second Maxio write send was blocked.")
    {
    }
}

internal sealed class MaxioWriteScope : IDisposable
{
    private sealed class State
    {
        public int Sent;
    }

    private static readonly AsyncLocal<State?> Current = new();
    private readonly State? _previous;
    private bool _disposed;

    private MaxioWriteScope()
    {
        _previous = Current.Value;
        Current.Value = new State();
    }

    public static MaxioWriteScope Begin() => new();

    public static bool IsReplay()
    {
        var state = Current.Value;
        return state is not null && Volatile.Read(ref state.Sent) != 0;
    }

    public static void MarkFirstSend()
    {
        var state = Current.Value;
        if (state is not null)
        {
            Interlocked.CompareExchange(ref state.Sent, 1, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Current.Value = _previous;
        _disposed = true;
    }
}
