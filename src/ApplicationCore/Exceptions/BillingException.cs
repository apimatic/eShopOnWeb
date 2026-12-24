using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingError { UnknownPlan, Rejected, Unavailable, Timeout, InvalidResponse }

public sealed class BillingException : Exception
{
    public BillingError Error { get; }

    public BillingException(BillingError error) : base(error switch
    {
        BillingError.UnknownPlan => "Select an available subscription plan.",
        BillingError.Rejected => "Billing could not accept this enrollment.",
        BillingError.Unavailable => "Subscription billing is unavailable.",
        BillingError.Timeout => "Billing timed out. Check your subscriptions before retrying.",
        _ => "The billing service returned an unexpected response."
    })
    {
        Error = error;
    }
}
