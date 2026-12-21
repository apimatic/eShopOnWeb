using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Thrown when a subscribe request meets another caller's unresolved claim (in flight, or
/// left unresolved by an ambiguous failure) and the bounded wait plus reference reconciliation
/// could not settle it. The caller can retry once the other request finishes.
/// </summary>
public class SubscriptionInProgressException : Exception
{
    public SubscriptionInProgressException(string message)
        : base(message)
    {
    }
}