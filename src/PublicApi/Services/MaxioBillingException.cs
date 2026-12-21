using System;

namespace Microsoft.eShopWeb.PublicApi.Services;

public enum MaxioBillingFailure
{
    /// <summary>The caller's request was rejected by the provider (4xx).</summary>
    Validation,

    /// <summary>The caller asked for something that does not exist.</summary>
    NotFound,

    /// <summary>Our configuration, quota or the provider itself is unavailable.</summary>
    Provider,

    /// <summary>The write may have reached the provider; its outcome is not yet settled.</summary>
    Unknown
}

/// <summary>
/// The single failure type exposed by the Maxio integration. Its message is always
/// caller-safe: SDK exception text and request bodies are never carried onto the wire.
/// </summary>
public sealed class MaxioBillingException : Exception
{
    public MaxioBillingException(MaxioBillingFailure failure, int statusCode, string message)
        : base(message)
    {
        Failure = failure;
        StatusCode = statusCode;
    }

    public MaxioBillingFailure Failure { get; }

    public int StatusCode { get; }
}
