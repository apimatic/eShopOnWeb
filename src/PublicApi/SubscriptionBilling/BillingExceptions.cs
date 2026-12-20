using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public enum ProviderFailureKind
{
    /// <summary>The provider says the referenced resource does not exist.</summary>
    NotFound,

    /// <summary>The provider rejected the request itself (validation, conflict, etc.).</summary>
    InvalidRequest,

    /// <summary>The provider answered with an error that is not the caller's fault.</summary>
    ProviderError,

    /// <summary>The provider could not be reached within the request budget.</summary>
    Unavailable,

    /// <summary>The request may or may not have reached the provider.</summary>
    Unknown
}

/// <summary>
/// The single failure type handed to endpoints by the Maxio boundary. Its
/// message is caller-safe; provider bodies stay in the logs.
/// </summary>
public sealed class MaxioProviderException : Exception
{
    public MaxioProviderException(
        string operation,
        string publicMessage,
        ProviderFailureKind kind,
        HttpStatusCode? statusCode = null,
        Exception? innerException = null)
        : base(publicMessage, innerException)
    {
        Operation = operation;
        Kind = kind;
        StatusCode = statusCode;
    }

    public string Operation { get; }

    public ProviderFailureKind Kind { get; }

    public HttpStatusCode? StatusCode { get; }

    public bool IsAmbiguousWrite =>
        Kind is ProviderFailureKind.Unknown
            or ProviderFailureKind.Unavailable
            or ProviderFailureKind.ProviderError;
}

/// <summary>A caller supplied a plan that is not offered by this application.</summary>
public sealed class SubscriptionRequestException : Exception
{
    public SubscriptionRequestException(string message) : base(message)
    {
    }
}

/// <summary>The caller already has a subscription, or one is still being settled.</summary>
public sealed class SubscriptionConflictException : Exception
{
    public SubscriptionConflictException(string message) : base(message)
    {
    }
}
