using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app cannot carry out the request. <see cref="Status"/> is what the caller gets, <see cref="Reason"/> says why.
/// </summary>
public class BillingException : Exception
{
    public BillingException(int status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
        Reason = reason;
    }

    public int Status { get; }
    public string Reason { get; }

    /// <summary>True when a write may have reached Maxio although we did not see its result.</summary>
    public bool OutcomeUnknown { get; init; }
}

public class MaxioNotFoundException : BillingException
{
    public MaxioNotFoundException(string reason, Exception? inner = null) : base(404, reason, inner) { }
}
