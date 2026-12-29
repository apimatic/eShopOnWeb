using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Card details in transit. Never persisted or logged; ToString is deliberately inert.</summary>
public sealed record CardInput(string Number, string Expiry, string SecurityCode, string? Name)
{
    public override string ToString() => "CardInput { ... }";
}

public record VaultedCard(string VaultId, string? Brand, string? LastDigits, string? Expiry, string? Name);

public record PayPalAuthorization(string Id, string Status, decimal? Amount, DateTimeOffset? CreatedAt, DateTimeOffset? ExpiresAt);

public record PayPalOrderResult(string Id, string Status, PayPalAuthorization? Authorization);

public record PayPalCapture(string Id, string Status, decimal? Amount, decimal? Fee, decimal? Net);

public record PayPalRefund(string Id, string Status, decimal? Amount, decimal? Fee, decimal? Net);

public record PayPalTransaction(string? TransactionId, string? ReferenceId, string? EventCode, string? Status,
    decimal? Amount, string? Currency, decimal? Fee, DateTimeOffset? Date, string? InvoiceId, string? CustomField);

public record TransactionPage(IReadOnlyList<PayPalTransaction> Transactions, int Page, int TotalPages, int TotalItems);

/// <summary>
/// The only failure type the payment services see. Carries a caller-safe message — never an SDK
/// exception message, a request body, or a response body.
/// </summary>
public class PaymentException : Exception
{
    public PaymentException(int statusCode, string code, string message, string? debugId = null, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
        DebugId = debugId;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }
    public string Code { get; }
    /// <summary>PayPal's correlation id (debug_id) when the error came from PayPal.</summary>
    public string? DebugId { get; }
    /// <summary>True when PayPal may or may not have acted (timeout, dropped connection, 5xx, unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }
    /// <summary>True when PayPal answered 4xx with a definite refusal.</summary>
    public bool Refused => !OutcomeUnknown;
}
