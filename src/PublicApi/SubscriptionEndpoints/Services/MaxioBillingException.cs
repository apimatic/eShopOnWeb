using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Services;

/// <summary>
/// The one failure type the subscription endpoints return to callers. It carries a caller-safe
/// message and a status chosen by failure kind; SDK types and raw provider bodies never cross
/// this boundary.
/// </summary>
public sealed class MaxioBillingException : Exception
{
    public MaxioBillingException(
        int statusCode, string message, Exception? innerException = null, bool outcomeUnknown = false)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }

    /// <summary>True when the provider may have acted before the connection failed.</summary>
    public bool OutcomeUnknown { get; }
}
