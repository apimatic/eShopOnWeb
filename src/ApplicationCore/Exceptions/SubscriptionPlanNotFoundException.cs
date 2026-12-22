using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planIdentifier)
        : base($"Subscription plan '{planIdentifier}' was not found in the billing system.")
    {
    }
}