using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The subscription request was understood but cannot be fulfilled; retrying it unchanged will not help.
/// </summary>
public class SubscriptionRejectedException : Exception
{
    public SubscriptionRejectedException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
