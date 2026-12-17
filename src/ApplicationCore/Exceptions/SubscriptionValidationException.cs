using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class SubscriptionValidationException : Exception
{
    public SubscriptionValidationException(string message) : base(message)
    {
    }
}

public class SubscriptionPlanNotFoundException : SubscriptionValidationException
{
    public SubscriptionPlanNotFoundException(string productHandle)
        : base($"Subscription plan '{productHandle}' was not found in the configured Maxio product family.")
    {
    }
}
