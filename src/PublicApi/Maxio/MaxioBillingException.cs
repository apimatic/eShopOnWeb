using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// A request the app could not carry out. <see cref="StatusCode"/> is the HTTP status the endpoint answers with
/// and <see cref="Exception.Message"/> is a caller-safe reason.
/// </summary>
public class MaxioBillingException : Exception
{
    public int StatusCode { get; }

    /// <summary>True when a write may have reached Maxio although the call failed (connection/timeout/unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; init; }

    public MaxioBillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
