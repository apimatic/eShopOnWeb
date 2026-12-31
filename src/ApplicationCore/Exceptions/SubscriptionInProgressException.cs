namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class SubscriptionInProgressException : BillingException
{
    public SubscriptionInProgressException()
        : base("A request for this subscription was just submitted. Check your subscriptions, or try again in a couple of minutes.")
    {
    }
}
