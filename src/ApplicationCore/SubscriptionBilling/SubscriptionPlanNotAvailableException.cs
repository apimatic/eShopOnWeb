using System;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public class SubscriptionPlanNotAvailableException : Exception
{
    public SubscriptionPlanNotAvailableException(string message) : base(message)
    {
    }
}
