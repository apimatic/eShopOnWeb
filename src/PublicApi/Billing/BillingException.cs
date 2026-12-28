using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum BillingFailure
{
    NotFound,
    InvalidRequest,
    Rejected,       // provider refused a well-formed request (422)
    Unavailable,    // provider/credential/transport problem on our side (502)
    Overloaded,     // quota (503)
    Timeout         // 504
}

/// <summary>Caller-safe failure; the message never carries SDK/provider internals.</summary>
public class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure, string message, Exception? inner = null) : base(message, inner)
    {
        Failure = failure;
    }
}
