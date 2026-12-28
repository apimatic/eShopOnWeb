using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class CardDetails
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM (MM/YY and MM/YYYY are also accepted).</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }

    // Never let card data reach a log line through ToString().
    public override string ToString() => "CardDetails(redacted)";

    public CardInput Validate()
    {
        var number = Regex.Replace(Number ?? "", @"[\s-]", "");
        if (!Regex.IsMatch(number, @"^\d{12,19}$")) throw PaymentException.Invalid("card.number must be 12-19 digits.");
        var exp = (Expiry ?? "").Trim();
        string normalized;
        var m = Regex.Match(exp, @"^(?<y>\d{4})-(?<m>\d{2})$");
        if (m.Success) normalized = $"{m.Groups["y"].Value}-{m.Groups["m"].Value}";
        else if ((m = Regex.Match(exp, @"^(?<m>\d{2})/(?<y>\d{2}|\d{4})$")).Success)
            normalized = $"{(m.Groups["y"].Value.Length == 2 ? "20" + m.Groups["y"].Value : m.Groups["y"].Value)}-{m.Groups["m"].Value}";
        else throw PaymentException.Invalid("card.expiry must be YYYY-MM.");
        var month = int.Parse(normalized[5..]);
        if (month is < 1 or > 12) throw PaymentException.Invalid("card.expiry month is invalid.");
        var cvv = (SecurityCode ?? "").Trim();
        if (!Regex.IsMatch(cvv, @"^\d{3,4}$")) throw PaymentException.Invalid("card.securityCode must be 3-4 digits.");
        var name = string.IsNullOrWhiteSpace(Name) ? null : Name.Trim();
        return new CardInput(name, number, normalized, cvv);
    }
}

public record OrderLineRequest(int CatalogItemId, int Quantity);
public class AddressDto
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public record PaymentDto(string Status, decimal Amount, string Currency, string? CardBrand, string? CardLast4,
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, DateTimeOffset? AuthorizationExpiresAt,
    string? CaptureId, string? CaptureStatus, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount,
    decimal RefundedAmount, IReadOnlyList<RefundDto> Refunds);
public record RefundDto(string RefundId, string? PayPalRefundId, string IdempotencyKey, decimal Amount, string? Status, DateTimeOffset CreatedAt);
public record OrderLineDto(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record OrderDto(int OrderId, DateTimeOffset OrderDate, decimal Total, string Currency, IReadOnlyList<OrderLineDto> Items, PaymentDto? Payment);
public record PaymentMethodDto(string PaymentMethodId, string? Brand, string Last4, string? Expiry, string Description, DateTimeOffset CreatedAt);

public record ReconciliationEntry(string? PayPalTransactionId, string? PayPalReferenceId, string? PayPalStatus, decimal? Amount, string? Currency,
    string? InitiatedAt, int? OrderId, string? Kind, string? Note);
public record ReconciliationReport(DateTimeOffset From, DateTimeOffset To, bool Complete, int PagesFetched, int WindowsFetched, string? Note,
    string? LastRefreshedDatetime, IReadOnlyList<ReconciliationEntry> Matched, IReadOnlyList<ReconciliationEntry> PayPalOnly,
    IReadOnlyList<ReconciliationEntry> EShopOnly);
