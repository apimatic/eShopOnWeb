using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be used: it is unreachable, throttling, or refusing our configuration.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>
/// The billing system understood the request and declined it, so repeating it unchanged will not help.
/// </summary>
public class SubscriptionRejectedException : Exception
{
    public SubscriptionRejectedException(string message) : base(message)
    {
    }
}

public class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string planHandle) : base($"No subscription plan found with handle '{planHandle}'")
    {
    }
}

/// <summary>
/// The authenticated identity no longer maps to a store account.
/// </summary>
public class ShopperNotFoundException : Exception
{
    public ShopperNotFoundException() : base("The signed-in user does not have a store account")
    {
    }
}
