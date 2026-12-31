namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBillingException : System.Exception
{
    public SubscriptionBillingException(
        int statusCode,
        string title,
        string message,
        bool outcomeUnknown = false,
        System.Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Title = title;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }
    public string Title { get; }
    public bool OutcomeUnknown { get; }
}
