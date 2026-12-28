namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A failure with a caller-safe message and the HTTP status the API should answer with.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
