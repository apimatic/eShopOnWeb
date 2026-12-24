using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure { Unavailable, InvalidResponse, Rejected, Timeout }

public sealed class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure) : base(failure switch
    {
        BillingFailure.Rejected => "Billing could not accept this enrollment.",
        BillingFailure.Timeout => "Billing timed out. Check your subscriptions before retrying.",
        BillingFailure.InvalidResponse => "Unexpected response from billing.",
        _ => "Billing is temporarily unavailable."
    }) => Failure = failure;
}
