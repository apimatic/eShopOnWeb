using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingException(int statusCode, string message, int? retryAfter = null)
    : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public int? RetryAfter { get; } = retryAfter;
}
