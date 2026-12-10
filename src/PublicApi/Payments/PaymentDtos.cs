using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Payments;

// ------------------------------------------------------------------ requests

public class AddressDto
{
    public string? CountryCode { get; set; }
    public string? PostalCode { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
}

/// <summary>
/// Card details as a shopper sends them. The common spellings of each field are accepted.
/// Lives only for the duration of the request: it is never stored, logged or echoed in an error.
/// </summary>
public class CardDetailsDto
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    /// <summary>YYYY-MM, MM/YY or MM/YYYY.</summary>
    public string? Expiry { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public AddressDto? BillingAddress { get; set; }

    public bool HasAny => !string.IsNullOrWhiteSpace(Number ?? CardNumber);

    public CardInput ToInput()
    {
        var number = new string((Number ?? CardNumber ?? "").Where(char.IsDigit).ToArray());
        if (number.Length < 13 || number.Length > 19)
            throw Invalid("The card number is not valid.");
        var expiry = NormalizeExpiry();
        var cvc = (SecurityCode ?? Cvv ?? Cvc ?? "").Trim();
        if (!Regex.IsMatch(cvc, @"^\d{3,4}$"))
            throw Invalid("The security code is not valid.");
        var addr = BillingAddress;
        return new CardInput
        {
            Number = number,
            Expiry = expiry,
            SecurityCode = cvc,
            Name = (Name ?? CardholderName)?.Trim() is { Length: > 0 } n ? n : null,
            BillingCountryCode = string.IsNullOrWhiteSpace(addr?.CountryCode) ? "US" : addr!.CountryCode!.Trim().ToUpperInvariant(),
            BillingPostalCode = addr?.PostalCode,
            BillingAddressLine1 = addr?.AddressLine1,
            BillingCity = addr?.City,
            BillingState = addr?.State,
        };
    }

    private string NormalizeExpiry()
    {
        int month, year;
        if (ExpiryMonth is int m && ExpiryYear is int y) { month = m; year = y; }
        else
        {
            var e = (Expiry ?? "").Trim();
            Match match;
            if ((match = Regex.Match(e, @"^(\d{4})-(\d{1,2})$")).Success) { year = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture); month = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture); }
            else if ((match = Regex.Match(e, @"^(\d{1,2})\s*/\s*(\d{2}|\d{4})$")).Success) { month = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture); year = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture); }
            else throw Invalid("The expiry date is not valid; use YYYY-MM.");
        }
        if (year < 100) year += 2000;
        if (month < 1 || month > 12 || year < 2000 || year > 2100)
            throw Invalid("The expiry date is not valid; use YYYY-MM.");
        return $"{year:D4}-{month:D2}";
    }

    private static PaymentException Invalid(string message) => new(400, "invalid_card", message);
}

public class CreateOrderRequestDto
{
    public List<OrderLineRequestDto>? Items { get; set; }
    public AddressDto? ShipToAddress { get; set; }
}

public class OrderLineRequestDto
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; } = 1;
}

public class PayRequestDto : CardDetailsDto
{
    /// <summary>One-off card (alternative to the flat card fields).</summary>
    public CardDetailsDto? Card { get; set; }
    /// <summary>A saved card of the signed-in shopper, instead of card details.</summary>
    public string? PaymentMethodId { get; set; }
}

public class SavePaymentMethodRequestDto : CardDetailsDto
{
    public CardDetailsDto? Card { get; set; }
    /// <summary>Optional: repeating the request under the same key returns the card already saved.</summary>
    public string? IdempotencyKey { get; set; }
}

public class RefundRequestDto
{
    /// <summary>Omit for a full refund of what is still refundable.</summary>
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
}

// ----------------------------------------------------------------- responses

public record OrderItemDto(int CatalogItemId, string ProductName, decimal UnitPrice, int Quantity);

public record RefundDto(string? RefundId, string Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);

public record CardSummaryDto(string? Brand, string? Last4);

public record PaymentStateDto
{
    public string State { get; init; } = PaymentStatesNone;
    public const string PaymentStatesNone = "None";
    public decimal Amount { get; init; }
    public string? Currency { get; init; }
    public CardSummaryDto? Card { get; init; }
    public string? PayPalOrderId { get; init; }
    public string? AuthorizationId { get; init; }
    public string? AuthorizationStatus { get; init; }
    public decimal? AuthorizedAmount { get; init; }
    public DateTimeOffset? AuthorizationExpiresAt { get; init; }
    public string? CaptureId { get; init; }
    public string? CaptureStatus { get; init; }
    public decimal? CapturedAmount { get; init; }
    public decimal? PayPalFee { get; init; }
    public decimal? NetAmount { get; init; }
    public DateTimeOffset? CapturedAt { get; init; }
    public decimal RefundedAmount { get; init; }
    public IReadOnlyList<RefundDto> Refunds { get; init; } = Array.Empty<RefundDto>();
    public string? LastError { get; init; }
}

public record OrderDto(int OrderId, string Status, decimal Total, string Currency, DateTimeOffset OrderDate,
    IReadOnlyList<OrderItemDto> Items, PaymentStateDto Payment);

public record RefundResultDto(string? RefundId, string Status, decimal Amount, int OrderId, string OrderStatus, decimal RefundedTotal, decimal RemainingRefundable);

public record PaymentMethodDto(string PaymentMethodId, string Brand, string Last4, string? Expiry, string Description, DateTimeOffset CreatedAt);

public record ReconciledTransactionDto(string TransactionId, string? EventCode, string? Status, decimal? Amount, string? Currency,
    decimal? Fee, DateTimeOffset? InitiatedAt, int? OrderId, string? MatchedBy, bool AmountMismatch);

public record LocalTransactionDto(string Kind, string PayPalId, int OrderId, decimal Amount, DateTimeOffset? At);

public record IncompleteWindowDto(DateTimeOffset From, DateTimeOffset To, int PagesRead, string Reason);

public record ReconciliationReportDto(
    DateTimeOffset From, DateTimeOffset To,
    /// <summary>False when any part of the range could not be read in full from PayPal; see IncompleteWindows.</summary>
    bool Complete,
    IReadOnlyList<IncompleteWindowDto> IncompleteWindows,
    int PayPalTransactionCount, int MatchedCount,
    IReadOnlyList<ReconciledTransactionDto> Matched,
    IReadOnlyList<ReconciledTransactionDto> PayPalOnly,
    IReadOnlyList<LocalTransactionDto> EShopOnly,
    string Note);
