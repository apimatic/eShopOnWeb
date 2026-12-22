using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Thrown when a Maxio subscription cannot be found (e.g. by its reference value).
/// </summary>
public class SubscriptionNotFoundException : Exception
{
    public SubscriptionNotFoundException(string reference)
        : base($"Subscription with reference '{reference}' was not found in Maxio.")
    {
    }
}