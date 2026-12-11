using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum BillingFailureKind
{
    /// <summary>The caller's request is invalid (e.g. an unknown plan). 400.</summary>
    InvalidRequest,
    /// <summary>The billing provider refused the request on its merits (validation). 422.</summary>
    Rejected,
    /// <summary>The billing provider is misconfigured, failing, or answered with something unreadable. 502.</summary>
    ProviderError,
    /// <summary>The billing provider is throttling us, or the plan list could not be read completely. 503.</summary>
    TemporarilyUnavailable,
    /// <summary>The billing provider did not answer in time / could not be reached. 504.</summary>
    Timeout,
}

/// <summary>
/// The one failure type the billing integration surfaces. It carries only caller-safe text:
/// SDK exception messages (which name the provider URL) never reach <see cref="Exception.Message"/>.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(BillingFailureKind kind, string message, Exception? innerException = null,
        HttpStatusCode? providerStatus = null, IReadOnlyList<string>? details = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatus = providerStatus;
        Details = details ?? Array.Empty<string>();
    }

    public BillingFailureKind Kind { get; }

    /// <summary>The HTTP status Maxio answered with, when it answered.</summary>
    public HttpStatusCode? ProviderStatus { get; }

    /// <summary>Provider validation messages that are safe to show the caller.</summary>
    public IReadOnlyList<string> Details { get; }

    public int HttpStatusCode => Kind switch
    {
        BillingFailureKind.InvalidRequest => 400,
        BillingFailureKind.Rejected => 422,
        BillingFailureKind.TemporarilyUnavailable => 503,
        BillingFailureKind.Timeout => 504,
        _ => 502,
    };
}
