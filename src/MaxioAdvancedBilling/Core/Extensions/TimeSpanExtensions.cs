using System;
using System.Threading;

namespace MaxioAdvancedBilling.Core.Extensions;

internal static class TimeSpanExtensions
{
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    extension(TimeSpan timeout)
    {
        public TimeSpan AsTimeout(string paramName)
        {
            if (timeout == Timeout.InfiniteTimeSpan)
                return timeout;

            if (timeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(paramName, timeout,
                    "A timeout must be greater than zero, or Timeout.InfiniteTimeSpan for no limit.");

            return timeout > MaxTimeout ? MaxTimeout : timeout;
        }
    }
}
