using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A request the app cannot carry out: answered with <see cref="StatusCode"/> and the reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>Maxio refused the call with a 4xx. <see cref="UpstreamStatus"/> is Maxio's status.</summary>
public class MaxioRefusal : BillingException
{
    public int UpstreamStatus { get; }

    public MaxioRefusal(int upstreamStatus, string reasons, Exception? inner = null)
        : base(Map(upstreamStatus), $"Maxio refused the request ({upstreamStatus}): {reasons}", inner)
    {
        UpstreamStatus = upstreamStatus;
    }

    // 401/403 are our credentials, 429 our quota: the caller did nothing wrong.
    private static int Map(int s) => s switch
    {
        401 or 403 => (int)HttpStatusCode.BadGateway,
        429 => (int)HttpStatusCode.ServiceUnavailable,
        _ => s
    };
}

/// <summary>The write may or may not have reached Maxio (5xx, transport failure, unreadable 2xx).</summary>
public class MaxioUnknownOutcome : BillingException
{
    public MaxioUnknownOutcome(string message, Exception? inner = null)
        : base((int)HttpStatusCode.BadGateway, message, inner)
    {
    }
}
