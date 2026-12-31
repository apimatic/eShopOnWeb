using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The subscription request was understood but cannot be fulfilled. The message is safe to show to the caller.
/// </summary>
public class SubscriptionRejectedException : Exception
{
    public SubscriptionRejectedException(string message) : base(message)
    {
    }
}
