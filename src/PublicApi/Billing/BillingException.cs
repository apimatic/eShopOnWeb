using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum BillingFailureKind
{
    /// <summary>The caller sent something invalid (e.g. a plan handle that is not offered).</summary>
    InvalidRequest,
    /// <summary>The resource does not exist for this caller (e.g. a subscription that is not theirs).</summary>
    NotFound,
    /// <summary>The request conflicts with the resource's current state (e.g. switching a canceled subscription).</summary>
    Conflict,
    /// <summary>Maxio rejected the request for business/validation reasons the caller can act on.</summary>
    Rejected,
    /// <summary>Maxio could not be reached, timed out, failed, or rejected our own credentials/quota.</summary>
    ProviderUnavailable,
    /// <summary>A required answer was cut short (page cap) so the request cannot be decided safely.</summary>
    Incomplete,
}

/// <summary>
/// The one failure type the subscription billing layer raises. Its <see cref="Exception.Message"/> is
/// caller-safe (no SDK types, URLs or secrets); the SDK exception, when any, is the inner exception.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(BillingFailureKind kind, string message, Exception? innerException = null,
        HttpStatusCode? providerStatus = null, IReadOnlyList<string>? providerErrors = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatus = providerStatus;
        ProviderErrors = providerErrors ?? Array.Empty<string>();
    }

    public BillingFailureKind Kind { get; }

    /// <summary>The HTTP status Maxio answered with, when it answered.</summary>
    public HttpStatusCode? ProviderStatus { get; }

    /// <summary>Maxio's own validation messages (only for <see cref="BillingFailureKind.Rejected"/>).</summary>
    public IReadOnlyList<string> ProviderErrors { get; }

    /// <summary>The HTTP status the PublicApi answers with for this failure.</summary>
    public int HttpStatusCode => Kind switch
    {
        BillingFailureKind.InvalidRequest => StatusCodes.BadRequest,
        BillingFailureKind.NotFound => StatusCodes.NotFound,
        BillingFailureKind.Conflict => StatusCodes.Conflict,
        BillingFailureKind.Rejected => StatusCodes.UnprocessableEntity,
        BillingFailureKind.Incomplete => StatusCodes.ServiceUnavailable,
        BillingFailureKind.ProviderUnavailable when ProviderStatus is System.Net.HttpStatusCode.TooManyRequests => StatusCodes.ServiceUnavailable,
        _ => StatusCodes.BadGateway,
    };

    private static class StatusCodes
    {
        public const int BadRequest = 400;
        public const int NotFound = 404;
        public const int Conflict = 409;
        public const int UnprocessableEntity = 422;
        public const int BadGateway = 502;
        public const int ServiceUnavailable = 503;
    }
}
