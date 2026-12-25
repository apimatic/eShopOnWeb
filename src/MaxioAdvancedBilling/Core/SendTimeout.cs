using System;
using System.Threading;
using MaxioAdvancedBilling.Core.Extensions;

namespace MaxioAdvancedBilling.Core;

internal sealed class SendTimeout
{
    private readonly TimeSpan _limit;
    private readonly TimeProvider _clock;

    private SendTimeout(TimeSpan limit, TimeProvider clock)
    {
        _limit = limit;
        _clock = clock;
    }

    public static SendTimeout Create(TimeSpan timeout, TimeProvider clock) =>
        new(timeout.AsTimeout(nameof(RequestOptions.Timeout)), clock);

    public SendTimeout For(RequestOptions? requestOptions) =>
        requestOptions?.Timeout is { } timeout
            ? new SendTimeout(timeout.AsTimeout(nameof(RequestOptions.Timeout)), _clock)
            : this;

    public Window Start(CancellationToken cancellationToken) =>
        _limit == Timeout.InfiniteTimeSpan
            ? new Unbounded(cancellationToken)
            : new Bounded(_limit, _clock, cancellationToken);

    internal abstract class Window : IDisposable
    {
        public abstract CancellationToken Token { get; }

        public abstract bool TryGetElapsed(out TimeSpan limit);

        public abstract void Dispose();
    }

    private sealed class Unbounded(CancellationToken cancellationToken) : Window
    {
        public override CancellationToken Token => cancellationToken;

        public override bool TryGetElapsed(out TimeSpan limit)
        {
            limit = default;
            return false;
        }

        public override void Dispose()
        {
        }
    }

    private sealed class Bounded : Window
    {
        private readonly TimeSpan _limit;
        private readonly CancellationToken _cancellationToken;
        private readonly CancellationTokenSource _source;
        private readonly ITimer _timer;

        public Bounded(TimeSpan limit, TimeProvider clock, CancellationToken cancellationToken)
        {
            _limit = limit;
            _cancellationToken = cancellationToken;
            _source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Token = _source.Token;
            _timer = clock.CreateTimer(CancelUnlessDisposed, _source, limit, Timeout.InfiniteTimeSpan);
        }

        public override CancellationToken Token { get; }

        public override bool TryGetElapsed(out TimeSpan limit)
        {
            limit = _limit;
            return _source.IsCancellationRequested && !_cancellationToken.IsCancellationRequested;
        }

        public override void Dispose()
        {
            _timer.Dispose();
            _source.Dispose();
        }

        private static void CancelUnlessDisposed(object? source)
        {
            try
            {
                (source as CancellationTokenSource)?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
