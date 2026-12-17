using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(int statusCode, string message, Guid correlationId)
        : base(message)
    {
        StatusCode = statusCode;
        CorrelationId = correlationId;
    }

    public int StatusCode { get; }
    public Guid CorrelationId { get; }
}
