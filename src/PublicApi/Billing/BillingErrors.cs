using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The application cannot carry out the request: answered as a 4xx with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner) => StatusCode = statusCode;
}

/// <summary>Maxio answered with a non-2xx status.</summary>
public class MaxioRefusal : Exception
{
    public int MaxioStatus { get; }
    public MaxioRefusal(int maxioStatus, string reason, Exception? inner = null) : base(reason, inner) => MaxioStatus = maxioStatus;

    /// <summary>Caller-facing status: the provider's 4xx about the caller's request stays a 4xx; our own credentials/quota and 5xx do not.</summary>
    public int CallerStatus => MaxioStatus switch
    {
        401 or 403 => 502,
        429 => 503,
        >= 400 and < 500 => MaxioStatus,
        _ => 502,
    };
}

/// <summary>A write whose outcome could not be settled (timeout / connection / unreadable 2xx).</summary>
public class MaxioUnknownOutcome : Exception
{
    public MaxioUnknownOutcome(string message, Exception? inner = null) : base(message, inner) { }
}
