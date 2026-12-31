using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request but refused it, e.g. because a payment method is required.
/// </summary>
public class SubscriptionRejectedException : Exception
{
    public SubscriptionRejectedException(string reason, Exception? innerException = null)
        : base($"The subscription could not be created: {reason}", innerException)
    {
    }
}
