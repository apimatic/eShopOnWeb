using System;

namespace Microsoft.eShopWeb.PublicApi.DebtManager;

/// <summary>What went wrong on a Spinwheel call, in terms the debt manager can act on.</summary>
public enum SpinwheelFailureKind
{
    /// <summary>Spinwheel refused the values sent (400/422).</summary>
    Rejected,
    /// <summary>Spinwheel does not know the user, debt or refresh (404).</summary>
    NotFound,
    /// <summary>Spinwheel reports a conflicting state (409).</summary>
    Conflict,
    /// <summary>Spinwheel is throttling the app's key (429).</summary>
    RateLimited,
    /// <summary>Spinwheel refused the app's own credentials (401/403) or none are configured.</summary>
    Credentials,
    /// <summary>Spinwheel failed, could not be reached, or answered with something unreadable.</summary>
    Unavailable,
    /// <summary>A write whose outcome is unknown: the connection died after Spinwheel may have acted.</summary>
    UnknownOutcome,
}

/// <summary>
/// A failed Spinwheel call, translated once at the gateway so the rest of the debt manager has a single
/// failure type. <see cref="Exception.Message"/> is a caller-safe reason; it never carries SDK type names or URLs.
/// </summary>
public sealed class SpinwheelFailure : Exception
{
    public SpinwheelFailure(SpinwheelFailureKind kind, string operation, int? providerStatus, string? providerCode,
        string reason, Exception? innerException = null)
        : base(reason, innerException)
    {
        Kind = kind;
        Operation = operation;
        ProviderStatus = providerStatus;
        ProviderCode = providerCode;
    }

    public SpinwheelFailureKind Kind { get; }

    /// <summary>The SDK operation that failed, e.g. <c>GetUser</c>.</summary>
    public string Operation { get; }

    /// <summary>The HTTP status Spinwheel answered with, when it answered.</summary>
    public int? ProviderStatus { get; }

    /// <summary>Spinwheel's <c>status.desc</c> code, e.g. <c>CREDIT_CARD_NOT_FOUND</c>.</summary>
    public string? ProviderCode { get; }

    public string Reason => Message;
}
