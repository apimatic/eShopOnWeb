using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// A request the billing integration cannot carry out; carries the HTTP status and a caller-safe reason.
/// </summary>
public class BillingException : Exception
{
    public int Status { get; }
    /// <summary>True when the provider may have acted (timeout, dropped connection, unreadable 2xx).</summary>
    public bool Unknown { get; }

    public BillingException(int status, string message, bool unknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Unknown = unknown;
    }
}
