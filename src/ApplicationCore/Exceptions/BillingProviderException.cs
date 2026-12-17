using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class BillingProviderException : Exception
{
    public BillingProviderException(
        string message,
        int? upstreamStatusCode = null,
        IReadOnlyList<string>? errors = null,
        bool isTimeout = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        UpstreamStatusCode = upstreamStatusCode;
        Errors = errors ?? Array.Empty<string>();
        IsTimeout = isTimeout;
    }

    public int? UpstreamStatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public bool IsTimeout { get; }
}
