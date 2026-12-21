using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public enum MaxioFailureKind
{
    InvalidRequest,
    NotFound,
    Unavailable,
    Conflict
}

/// <summary>
/// Caller-safe failure from the billing integration. SDK exception messages,
/// bodies and exception type names never reach the HTTP response.
/// </summary>
public sealed class MaxioGatewayException : Exception
{
    public MaxioFailureKind Kind { get; }
    public HttpStatusCode? ProviderStatus { get; }
    public bool IsUnknownWriteOutcome { get; }

    public MaxioGatewayException(
        MaxioFailureKind kind,
        string message,
        HttpStatusCode? providerStatus = null,
        bool isUnknownWriteOutcome = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatus = providerStatus;
        IsUnknownWriteOutcome = isUnknownWriteOutcome;
    }

    public static MaxioGatewayException Invalid(string message, HttpStatusCode? status = null, Exception? inner = null) =>
        new(MaxioFailureKind.InvalidRequest, message, status, innerException: inner);

    public static MaxioGatewayException Unavailable(string message, Exception? inner = null, bool unknown = false) =>
        new(MaxioFailureKind.Unavailable, message, null, unknown, inner);

    public static MaxioGatewayException Conflict(string message) =>
        new(MaxioFailureKind.Conflict, message);
}
