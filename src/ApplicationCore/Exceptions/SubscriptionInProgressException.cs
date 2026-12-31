namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Another request for the same subscription is still running.
/// </summary>
public class SubscriptionInProgressException : DuplicateException
{
    public SubscriptionInProgressException()
        : base("This subscription request is already being processed. Check your subscriptions in a moment.")
    {
    }
}
