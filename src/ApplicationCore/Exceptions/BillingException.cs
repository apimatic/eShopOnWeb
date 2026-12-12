using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base type for failures talking to the billing system. Messages are safe to return to API callers: they never
/// carry provider exception text, URLs or credentials.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>The billing system refused the request (validation, business rule). Retrying the same request will not help.</summary>
public class BillingRequestRejectedException : BillingException
{
    public BillingRequestRejectedException(string message, IReadOnlyList<string> errors, int? providerStatusCode, Exception? innerException = null)
        : base(message, innerException)
    {
        Errors = errors;
        ProviderStatusCode = providerStatusCode;
    }

    public IReadOnlyList<string> Errors { get; }
    public int? ProviderStatusCode { get; }
}

/// <summary>
/// The billing system could not be reached or answered with a failure that is not the caller's fault
/// (our credentials/configuration, provider outage, unreadable response).
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, bool isTransient, int? providerStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        IsTransient = isTransient;
        ProviderStatusCode = providerStatusCode;
    }

    /// <summary>True when retrying later may succeed (rate limit, timeout, connection failure, provider 5xx).</summary>
    public bool IsTransient { get; }
    public int? ProviderStatusCode { get; }
}

/// <summary>
/// A write may have been applied by the billing system but could not be confirmed, even by re-reading it by
/// reference. The claim is kept so the next request reconciles before writing again.
/// </summary>
public class BillingOutcomeUnknownException : BillingException
{
    public BillingOutcomeUnknownException(string message, string reference, Exception? innerException = null)
        : base(message, innerException)
    {
        Reference = reference;
    }

    public string Reference { get; }
}
