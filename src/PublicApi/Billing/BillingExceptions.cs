using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// A request the app cannot carry out: becomes a 4xx (or 5xx) answer with the reason.
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>Maxio refused a call with a 4xx. <see cref="MaxioStatus"/> is the status Maxio sent.</summary>
public sealed class MaxioRefusalException : BillingException
{
    public int MaxioStatus { get; }

    public MaxioRefusalException(int maxioStatus, string message, Exception? inner = null)
        : base(MapStatus(maxioStatus), message, inner)
    {
        MaxioStatus = maxioStatus;
    }

    // Our own credentials / quota are not the caller's fault; everything else is passed on.
    private static int MapStatus(int s) => s switch
    {
        401 or 403 => 502,
        429 => 503,
        >= 400 and < 500 => s,
        _ => 502
    };
}

/// <summary>A write whose outcome is not known (connection failure, timeout, 5xx, unreadable 2xx).</summary>
public sealed class UnknownOutcomeException : BillingException
{
    public UnknownOutcomeException(string message, Exception? inner = null) : base(502, message, inner)
    {
    }
}
