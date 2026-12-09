using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app cannot carry out a billing request. Surfaces as an HTTP status with a reason
/// (see ExceptionMiddleware).
/// </summary>
public class BillingFailure : Exception
{
    public BillingFailure(int status, string reason, bool transport = false, Exception? inner = null)
        : base(reason, inner)
    {
        Status = status;
        Transport = transport;
    }

    public int Status { get; }

    /// <summary>True when no usable answer came back from Maxio, so a write may or may not have landed.</summary>
    public bool Transport { get; }
}

/// <summary>What a 422 from Maxio means for the caller.</summary>
public enum MaxioErrorKind
{
    /// <summary>A read: nothing was changed.</summary>
    Read,
    /// <summary>The subscription's state refuses the action (409).</summary>
    State,
    /// <summary>The input is invalid (422).</summary>
    Input
}
