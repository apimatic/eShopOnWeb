using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out: surfaced as an HTTP status with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    /// <summary>The call failed in a way that leaves it unknown whether Maxio applied a write.</summary>
    public bool OutcomeUnknown { get; init; }

    /// <summary>The unknown outcome could not be settled by re-reading Maxio; claims must be kept.</summary>
    public bool Unresolved { get; init; }

    public BillingException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }
}
