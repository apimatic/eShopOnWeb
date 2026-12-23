using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionOutcomePendingException : Exception
{
    public SubscriptionOutcomePendingException() : base("A prior billing write is still being reconciled.")
    {
    }
}

public sealed class SubscriptionPlanUnavailableException : Exception
{
    public SubscriptionPlanUnavailableException() : base("The requested subscription plan is not available.")
    {
    }
}

public sealed class SubscriptionAccountIncompleteException : Exception
{
    public SubscriptionAccountIncompleteException() : base("The account needs an email address before billing can be enabled.")
    {
    }
}
