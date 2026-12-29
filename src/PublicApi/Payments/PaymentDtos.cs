using System.Collections.Generic;
using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>One-off card details. Never persisted, never logged: <see cref="ToString"/> is redacted.</summary>
public sealed class CardInput
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public override string ToString() => "CardInput [redacted]";

    public string? Validate()
    {
        var digits = (Number ?? string.Empty).Replace(" ", "").Replace("-", "");
        if (digits.Length < 12 || digits.Length > 19 || !System.Linq.Enumerable.All(digits, char.IsDigit))
            return "card.number must be 12 to 19 digits";
        if (string.IsNullOrWhiteSpace(Expiry)
            || !DateTime.TryParseExact(Expiry, "yyyy-MM", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _))
            return "card.expiry must be formatted YYYY-MM";
        if (string.IsNullOrWhiteSpace(SecurityCode) || SecurityCode.Length is < 3 or > 4
            || !System.Linq.Enumerable.All(SecurityCode, char.IsDigit))
            return "card.securityCode must be 3 or 4 digits";
        return null;
    }

    public string NormalizedNumber => (Number ?? string.Empty).Replace(" ", "").Replace("-", "");
}

public sealed class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>ISO 3166-1 alpha-2, e.g. US.</summary>
    public string? CountryCode { get; set; }
}

public sealed record AuthorizationInfo(string Id, string Status, decimal Amount, string Currency,
    DateTimeOffset? ExpiresAt, DateTimeOffset? CreatedAt);

public sealed record CaptureInfo(string Id, string Status, decimal? Amount, decimal? Gross, decimal? Fee, decimal? Net,
    string? Currency);

public sealed record RefundInfo(string Id, string Status, decimal? Amount, string? Currency);

public sealed record AuthorizeResult(bool PayerActionRequired, string? Status, string? CardBrand, string? CardLastDigits,
    AuthorizationInfo? Authorization);

public sealed record VaultedCard(string TokenId, string? Brand, string? LastDigits, string? Expiry, string? HolderName);

public sealed record PayPalTransaction(string TransactionId, string? ReferenceId, string? EventCode, string? Status,
    decimal? Amount, string? Currency, decimal? Fee, DateTimeOffset? Initiated, string? CustomField, string? InvoiceId);

public sealed record TransactionPage(IReadOnlyList<PayPalTransaction> Transactions, int Page, int TotalPages,
    DateTimeOffset? LastRefreshed);
