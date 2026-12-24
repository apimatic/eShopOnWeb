using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure { UnknownPlan, Rejected, Unavailable, Timeout, InvalidResponse }

public sealed class BillingException : Exception
{
    public BillingFailure Failure { get; }

    public BillingException(BillingFailure failure) : base(failure switch
    {
        BillingFailure.UnknownPlan => "This subscription plan is not available.",
        BillingFailure.Rejected => "The billing provider declined this enrollment.",
        BillingFailure.Unavailable => "Subscription billing is temporarily unavailable.",
        BillingFailure.Timeout => "The billing provider did not respond in time. Check your subscriptions before retrying.",
        _ => "The billing provider returned an unexpected response."
    }) => Failure = failure;
}
