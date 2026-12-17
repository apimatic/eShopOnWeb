using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string identifier)
        : base($"No subscription plan matching '{identifier}' was found in the configured Maxio product family.")
    {
    }
}
