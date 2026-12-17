using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionBillingException : Exception
{
    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }

    public SubscriptionBillingException(
        int statusCode,
        string message,
        IReadOnlyList<string>? errors = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }
}
