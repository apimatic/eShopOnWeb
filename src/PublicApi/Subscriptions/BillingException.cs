using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class BillingException(int statusCode, string message, string? upstreamOperation = null,
    int? upstreamStatus = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string? UpstreamOperation { get; } = upstreamOperation;
    public int? UpstreamStatus { get; } = upstreamStatus;
}
