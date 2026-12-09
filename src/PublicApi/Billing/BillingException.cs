using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A billing request the app cannot carry out; carries the caller-facing status and reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }

    /// <summary>True when a write's connection failed and the provider may or may not have acted.</summary>
    public bool OutcomeUnknown { get; }

    public BillingException(int status, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        OutcomeUnknown = outcomeUnknown;
    }

    /// <summary>Maps the provider's status onto the status the caller sees.</summary>
    public static int MapProviderStatus(HttpStatusCode status) => (int)status switch
    {
        401 or 403 => 502,           // our credentials, not the caller's
        429 => 503,                  // our quota
        >= 400 and < 500 => (int)status,
        _ => 502,
    };
}
