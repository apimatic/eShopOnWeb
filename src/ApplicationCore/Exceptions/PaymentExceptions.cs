using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>The caller asked for something that does not exist or is not theirs.</summary>
public class ResourceNotFoundException : Exception
{
    public ResourceNotFoundException(string message) : base(message) { }
}

/// <summary>The request is malformed or violates a business rule the caller can fix.</summary>
public class PaymentValidationException : Exception
{
    public PaymentValidationException(string message) : base(message) { }
}

/// <summary>The request conflicts with the current state (or with an operation in progress).</summary>
public class PaymentConflictException : Exception
{
    public PaymentConflictException(string message) : base(message) { }
}

/// <summary>The card or the provider declined the payment. Nothing is held.</summary>
public class PaymentDeclinedException : Exception
{
    public PaymentDeclinedException(string message) : base(message) { }
}

/// <summary>The provider asked for shopper approval in a browser (e.g. 3-D Secure), which this integration does not support.</summary>
public class PaymentActionRequiredException : Exception
{
    public PaymentActionRequiredException(string message) : base(message) { }
}

/// <summary>The hold expired and could not be renewed; an operator must ask the shopper to pay again or cancel.</summary>
public class AuthorizationNotRenewableException : Exception
{
    public AuthorizationNotRenewableException(string message) : base(message) { }
}

public enum PaymentProviderFailure
{
    /// <summary>The provider refused the request (4xx other than auth/rate-limit). Nothing happened.</summary>
    Rejected,
    /// <summary>The provider could not be used (credentials, rate limit, outage, unreadable error). Nothing happened that we know of.</summary>
    Unavailable,
    /// <summary>A write may have taken effect, and neither a replay nor a re-read could settle it.</summary>
    OutcomeUnknown
}

/// <summary>A failure talking to the payment provider. Messages are safe to show to callers (no card data).</summary>
public class PaymentProviderException : Exception
{
    public PaymentProviderException(string message, PaymentProviderFailure failure, int? providerStatusCode = null,
        string? providerErrorName = null, string? debugId = null, IReadOnlyList<string>? issues = null, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
        ProviderStatusCode = providerStatusCode;
        ProviderErrorName = providerErrorName;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
    }

    public PaymentProviderFailure Failure { get; }
    public int? ProviderStatusCode { get; }
    public string? ProviderErrorName { get; }
    /// <summary>The provider's correlation id for this failure (quote it to provider support).</summary>
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }
}
