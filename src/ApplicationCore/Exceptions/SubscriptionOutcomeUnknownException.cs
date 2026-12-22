using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// A subscribe write whose outcome is unknown: the connection failed (or the response was
/// unreadable) after the request may already have reached the provider, and re-reading the
/// provider by the write's reference did not settle it. The claim is kept so the next attempt for
/// the same user and plan settles the outcome instead of creating a duplicate.
/// </summary>
public class SubscriptionOutcomeUnknownException : Exception
{
    public SubscriptionOutcomeUnknownException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}