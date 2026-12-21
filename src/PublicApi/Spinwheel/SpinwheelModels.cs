using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// A single debt, normalized from a Spinwheel liability object.
/// </summary>
public sealed class SpinwheelDebt
{
    public string DebtId { get; init; } = string.Empty;
    public DebtType Type { get; init; }
    public decimal Balance { get; init; }
    public bool CanBePaid { get; init; }
    public IReadOnlyList<string> Missing { get; init; } = new List<string>();

    /// <summary>True when Spinwheel reports a real-time balance refresh is available.</summary>
    public bool SupportsBalanceRefresh { get; init; }
}

/// <summary>
/// Outcome of a Spinwheel call that can fail with an upstream status that should be
/// surfaced to the caller as a 4xx reason.
/// </summary>
public sealed class SpinwheelResult<T>
{
    public bool IsSuccess { get; private init; }
    public T? Value { get; private init; }

    /// <summary>The upstream HTTP status Spinwheel returned (for failures).</summary>
    public int UpstreamStatusCode { get; private init; }

    /// <summary>A human-readable reason for a failure.</summary>
    public string? Reason { get; private init; }

    public static SpinwheelResult<T> Ok(T value) => new() { IsSuccess = true, Value = value };

    public static SpinwheelResult<T> Fail(int upstreamStatusCode, string reason) =>
        new() { IsSuccess = false, UpstreamStatusCode = upstreamStatusCode, Reason = reason };
}

/// <summary>Outcome of saving a single debt's account details.</summary>
public sealed class SaveDetailsOutcome
{
    public bool Saved { get; init; }
    public string? Reason { get; init; }

    /// <summary>The upstream status Spinwheel returned, or 0 when the failure was local (validation).</summary>
    public int UpstreamStatusCode { get; init; }

    public static SaveDetailsOutcome Success() => new() { Saved = true };

    public static SaveDetailsOutcome Failure(string reason, int upstreamStatusCode = 0) =>
        new() { Saved = false, Reason = reason, UpstreamStatusCode = upstreamStatusCode };
}

/// <summary>Result of resolving payment rails for one liability.</summary>
public sealed class PaymentRailOutcome
{
    public string DebtId { get; init; } = string.Empty;
    public bool CanBePaid { get; init; }

    /// <summary>Spinwheel's rails status (SUPPORTED, NOT_SUPPORTED, LIABILITY_NOT_FOUND, ...).</summary>
    public string? Status { get; init; }
}

/// <summary>Account details supplied by a shopper for one debt.</summary>
public sealed class DebtDetailsInput
{
    public string? AccountNumber { get; init; }
    public BillingAddressInput? BillingAddress { get; init; }

    /// <summary>Card expiry in MM/YYYY form.</summary>
    public string? CardExpiry { get; init; }

    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(AccountNumber) && BillingAddress is null && string.IsNullOrWhiteSpace(CardExpiry);
}

public sealed class BillingAddressInput
{
    public string? Line1 { get; init; }
    public string? Line2 { get; init; }
    public string? City { get; init; }
    public string? State { get; init; }
    public string? Zip { get; init; }

    public bool HasAnyValue =>
        !string.IsNullOrWhiteSpace(Line1) || !string.IsNullOrWhiteSpace(Line2) ||
        !string.IsNullOrWhiteSpace(City) || !string.IsNullOrWhiteSpace(State) ||
        !string.IsNullOrWhiteSpace(Zip);
}

/// <summary>Aggregated status of an in-flight balance refresh.</summary>
public sealed class RefreshStatus
{
    public bool AllDone { get; init; }

    /// <summary>True when Spinwheel returned no transactions for the request id (e.g. unknown id).</summary>
    public bool IsEmpty { get; init; }
}
