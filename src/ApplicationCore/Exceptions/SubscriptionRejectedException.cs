using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The subscription cannot be created as requested. The message is safe to show to the shopper.
/// </summary>
public class SubscriptionRejectedException : Exception
{
    public SubscriptionRejectedException(string message) : base(message)
    {
    }
}
