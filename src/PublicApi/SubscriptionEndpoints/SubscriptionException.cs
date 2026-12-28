using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A failure already translated to a caller-safe message and HTTP status.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionException(int statusCode, string message, bool fromProvider = false,
        int? upstreamStatus = null, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
        FromProvider = fromProvider;
        UpstreamStatus = upstreamStatus;
    }

    /// <summary>HTTP status returned to the caller.</summary>
    public int StatusCode { get; }

    /// <summary>True when the failure came from (or may have happened at) Maxio rather than local validation.</summary>
    public bool FromProvider { get; }

    /// <summary>The status Maxio answered with, when it answered.</summary>
    public int? UpstreamStatus { get; }
}
