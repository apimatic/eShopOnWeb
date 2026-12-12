using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>The requested plan is not one the application offers.</summary>
public class PlanNotOfferedException : Exception
{
    public PlanNotOfferedException(string message) : base(message)
    {
    }
}

/// <summary>The shopper already holds a subscription in this product family on a different plan.</summary>
public class SubscriptionConflictException : Exception
{
    public SubscriptionConflictException(string message) : base(message)
    {
    }
}

/// <summary>The authenticated user no longer exists in the identity store.</summary>
public class SubscriberNotFoundException : Exception
{
    public SubscriberNotFoundException() : base("No shopper account was found for the authenticated user.")
    {
    }
}
