using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle)
        : base($"No subscribable plan with handle '{planHandle}' was found in the configured Maxio product family.")
    {
    }
}

public sealed class ActiveSubscriptionExistsException : Exception
{
    public ActiveSubscriptionExistsException(string message) : base(message)
    {
    }
}

public sealed class BillingUnavailableException : Exception
{
    public BillingUnavailableException(string message) : base(message)
    {
    }
}
