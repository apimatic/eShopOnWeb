namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBillingException : System.Exception
{
    public SubscriptionBillingException(int statusCode, string message, bool outcomeUnknown = false)
        : base(message)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }
    public bool OutcomeUnknown { get; }
}
