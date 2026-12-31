using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>The request was understood, but this user or plan cannot be subscribed.</summary>
public class SubscriptionNotAllowedException : Exception
{
    public SubscriptionNotAllowedException(string message) : base(message)
    {
    }
}
