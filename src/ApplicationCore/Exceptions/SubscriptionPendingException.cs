using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// A previous subscribe request for this user+plan left its claim in an unknown state and the
/// settlement re-read could not establish the outcome either. The claim row is deliberately left
/// in place (never silently expired) so the next GET /api/my-subscriptions call can settle it.
/// Mapped to 503 at the API boundary — retry shortly.
/// </summary>
public class SubscriptionPendingException : Exception
{
    public SubscriptionPendingException(string message) : base(message)
    {
    }

    public SubscriptionPendingException(string message, Exception? innerException) : base(message, innerException)
    {
    }
}