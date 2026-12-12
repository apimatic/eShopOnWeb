using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// A billing failure translated for PublicApi callers. <see cref="StatusCode"/> is the status our own
/// caller receives and <see cref="Exception.Message"/> is caller-safe (never an SDK message).
/// </summary>
public class BillingException : Exception
{
    public BillingException(int statusCode, string message, Exception? innerException = null, int? providerStatusCode = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ProviderStatusCode = providerStatusCode;
    }

    /// <summary>HTTP status returned to the PublicApi caller.</summary>
    public int StatusCode { get; }

    /// <summary>HTTP status Maxio answered with, when it answered at all.</summary>
    public int? ProviderStatusCode { get; }

    /// <summary>Caller-actionable detail (e.g. Maxio validation messages); empty when there is none.</summary>
    public virtual IReadOnlyList<string> Errors => Array.Empty<string>();
}

/// <summary>Maxio refused the request as invalid (422) — the caller can act on the listed errors.</summary>
public sealed class BillingRejectedException : BillingException
{
    private readonly IReadOnlyList<string> _errors;

    public BillingRejectedException(string message, IReadOnlyList<string> errors, Exception? innerException, int providerStatusCode)
        : base(StatusCodes.Status422UnprocessableEntity, message, innerException, providerStatusCode)
    {
        _errors = errors;
    }

    public override IReadOnlyList<string> Errors => _errors;
}

/// <summary>
/// A write whose outcome is unknown: the connection failed (or the response was unreadable) after the
/// request may already have reached Maxio. Never reported as a failure — callers settle it by re-reading.
/// </summary>
public sealed class BillingOutcomeUnknownException : BillingException
{
    public BillingOutcomeUnknownException(string message, Exception innerException)
        : base(StatusCodes.Status503ServiceUnavailable, message, innerException)
    {
    }
}
