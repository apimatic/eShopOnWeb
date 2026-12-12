using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>What went wrong, from the caller's point of view.</summary>
public enum BillingErrorKind
{
    /// <summary>The caller sent something invalid (e.g. a plan this store does not offer).</summary>
    InvalidRequest,

    /// <summary>The billing provider rejected the caller's request with reasons the caller can act on.</summary>
    Rejected,

    /// <summary>The plan catalog could not be read completely, so the request could not be checked.</summary>
    CatalogIncomplete,

    /// <summary>The write may or may not have happened and could not be confirmed; retrying is safe.</summary>
    OutcomeUnknown,

    /// <summary>Our own billing configuration is wrong (credentials, site, product family).</summary>
    Misconfigured,

    /// <summary>The provider is unreachable, slow, throttling us, or answered something unreadable.</summary>
    Unavailable,
}

/// <summary>
/// The single failure type the billing layer raises. <see cref="Exception.Message"/> is always caller-safe:
/// it never carries an SDK message, a request URI, a credential or a request body.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(BillingErrorKind kind, string safeMessage, Exception? inner = null,
        HttpStatusCode? providerStatus = null, IReadOnlyList<string>? errors = null)
        : base(safeMessage, inner)
    {
        Kind = kind;
        ProviderStatus = providerStatus;
        Errors = errors ?? Array.Empty<string>();
    }

    public BillingErrorKind Kind { get; }

    /// <summary>The provider's HTTP status, when the provider answered.</summary>
    public HttpStatusCode? ProviderStatus { get; }

    /// <summary>Provider validation messages safe to show to the caller (from a 422 body).</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>The HTTP status this failure is presented with at the API boundary.</summary>
    public int HttpStatus => Kind switch
    {
        BillingErrorKind.InvalidRequest => StatusCodes.Status400BadRequest,
        BillingErrorKind.Rejected => StatusCodes.Status422UnprocessableEntity,
        BillingErrorKind.CatalogIncomplete => StatusCodes.Status503ServiceUnavailable,
        BillingErrorKind.OutcomeUnknown => StatusCodes.Status503ServiceUnavailable,
        BillingErrorKind.Misconfigured => StatusCodes.Status502BadGateway,
        _ => StatusCodes.Status502BadGateway,
    };

    private static class StatusCodes
    {
        public const int Status400BadRequest = 400;
        public const int Status422UnprocessableEntity = 422;
        public const int Status502BadGateway = 502;
        public const int Status503ServiceUnavailable = 503;
    }
}
