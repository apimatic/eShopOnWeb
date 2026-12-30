using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>Base type for billing failures. Messages are caller-safe: no provider internals, no secrets.</summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

/// <summary>The caller's request is invalid (for example an unknown plan handle). Maps to 400.</summary>
public sealed class BillingValidationException : BillingException
{
    public BillingValidationException(string message) : base(message)
    {
    }
}

/// <summary>The requested billing resource does not exist for this caller. Maps to 404.</summary>
public sealed class BillingNotFoundException : BillingException
{
    public BillingNotFoundException(string message) : base(message)
    {
    }
}

/// <summary>The request conflicts with the resource's current state (e.g. switching a canceled subscription). Maps to 409.</summary>
public sealed class BillingConflictException : BillingException
{
    public BillingConflictException(string message) : base(message)
    {
    }
}

/// <summary>What went wrong talking to the billing provider.</summary>
public enum BillingFailureKind
{
    /// <summary>The provider refused the request as invalid for the caller (provider 4xx other than auth/throttling).</summary>
    Rejected,
    /// <summary>Our own credentials or configuration were refused (provider 401/403) — not the caller's fault.</summary>
    Misconfigured,
    /// <summary>The provider throttled us (429).</summary>
    Throttled,
    /// <summary>The provider failed, was unreachable, or answered with something unreadable.</summary>
    Unavailable,
    /// <summary>The provider did not answer in time.</summary>
    Timeout,
}

/// <summary>A failure reported by, or while reaching, the billing provider.</summary>
public sealed class BillingProviderException : BillingException
{
    public BillingProviderException(string message, BillingFailureKind kind, int? providerStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatusCode = providerStatusCode;
    }

    public BillingFailureKind Kind { get; }

    /// <summary>The provider's HTTP status, when it answered.</summary>
    public int? ProviderStatusCode { get; }
}
