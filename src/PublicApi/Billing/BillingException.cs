using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one failure type the billing layer surfaces to endpoints. It carries the HTTP status the caller
/// should receive and a caller-safe message — never an SDK exception message, URL or type name.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(int statusCode, string message, IReadOnlyList<string>? errors = null,
        bool outcomeUnknown = false, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
        OutcomeUnknown = outcomeUnknown;
    }

    /// <summary>HTTP status for the caller.</summary>
    public int StatusCode { get; }

    /// <summary>Validation messages returned by Maxio, when it refused the request.</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>True when a write may or may not have taken effect at Maxio; the caller may retry safely.</summary>
    public bool OutcomeUnknown { get; }
}

/// <summary>
/// Internal signal: Maxio produced no usable response (connection failure, per-attempt timeout, or the call
/// budget ran out). On a write this means the outcome is unknown and must be settled by a read.
/// </summary>
internal sealed class MaxioUnreachableException : Exception
{
    public MaxioUnreachableException(string operation, bool timedOut, Exception innerException)
        : base($"Maxio {operation} produced no response.", innerException)
    {
        Operation = operation;
        TimedOut = timedOut;
    }

    public string Operation { get; }

    public bool TimedOut { get; }
}
