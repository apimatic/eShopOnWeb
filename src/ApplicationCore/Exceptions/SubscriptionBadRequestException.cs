using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The subscription request cannot be fulfilled as sent (unknown plan, missing
/// identity, and similar client errors).
/// </summary>
public class SubscriptionBadRequestException : Exception
{
    public SubscriptionBadRequestException(string message) : base(message)
    {
    }
}
