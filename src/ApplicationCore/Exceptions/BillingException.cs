using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    UnknownPlan,
    Rejected,
    Unavailable,
    InvalidResponse
}

public sealed class BillingException(BillingFailure failure) : Exception(failure switch
{
    BillingFailure.UnknownPlan => "This subscription plan is not available.",
    BillingFailure.Rejected => "Billing declined the enrollment. Check your account and plan details.",
    BillingFailure.Unavailable => "Subscription billing is temporarily unavailable.",
    _ => "Could not confirm the result with the billing provider. Check your subscriptions before retrying."
})
{
    public BillingFailure Failure { get; } = failure;
}
