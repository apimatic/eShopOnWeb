using System;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Do not include upstream bodies, request URLs or credentials in client-facing errors.
public sealed class MaxioException : Exception
{
    public HttpStatusCode? UpstreamStatus { get; }

    internal MaxioException(HttpStatusCode? upstreamStatus = null)
        : base("Billing request failed.")
    {
        UpstreamStatus = upstreamStatus;
    }

    internal static MaxioException Configuration() => new(HttpStatusCode.ServiceUnavailable);
}
