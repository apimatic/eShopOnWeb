using System;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class SubscriptionConflictException : Exception
{
    public SubscriptionConflictException(CustomerSubscription existing)
        : base($"You already have a '{existing.PlanHandle}' subscription in state '{existing.State}'. " +
               "Changing plans is not supported.")
    {
    }
}
