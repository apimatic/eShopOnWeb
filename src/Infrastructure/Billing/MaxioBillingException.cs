using System;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioBillingException : Exception
{
    internal MaxioBillingException(HttpStatusCode? upstreamStatus = null, TimeSpan? retryAfter = null)
        : base("The billing service could not complete the request.")
    {
        UpstreamStatus = upstreamStatus;
        RetryAfter = retryAfter;
    }

    public HttpStatusCode? UpstreamStatus { get; }
    public TimeSpan? RetryAfter { get; }
}
