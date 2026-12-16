using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public sealed class OrderLineInput
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public sealed class ShippingAddressInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public sealed class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public sealed class PaymentCardInput
{
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public override string ToString() => "[redacted card details]";
}

public sealed record OrderWithRefunds(Order Order, IReadOnlyList<PaymentRefund> Refunds);

public sealed record RefundOperationResult(
    Order Order,
    IReadOnlyList<PaymentRefund> Refunds,
    PaymentRefund Refund);

public sealed class PayPalTransactionRecord
{
    public string TransactionId { get; set; } = string.Empty;
    [JsonPropertyName("paypalReferenceId")]
    public string? PayPalReferenceId { get; set; }
    [JsonPropertyName("paypalReferenceIdType")]
    public string? PayPalReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public DateTimeOffset? UpdatedDate { get; set; }
    public decimal? Amount { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? Currency { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? Subject { get; set; }
    public string? Note { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
}

public sealed class ReconciliationMatch
{
    public int OrderId { get; set; }
    public string OrderStatus { get; set; } = string.Empty;
    public decimal OrderTotal { get; set; }
    public string OrderCurrency { get; set; } = string.Empty;
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    [JsonPropertyName("paypalAuthorizationId")]
    public string? PayPalAuthorizationId { get; set; }
    [JsonPropertyName("paypalCaptureId")]
    public string? PayPalCaptureId { get; set; }
    public PayPalTransactionRecord Transaction { get; set; } = new();
}

public sealed class ReconciliationOrderRecord
{
    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    [JsonPropertyName("paypalOrderId")]
    public string? PayPalOrderId { get; set; }
    [JsonPropertyName("paypalAuthorizationId")]
    public string? PayPalAuthorizationId { get; set; }
    [JsonPropertyName("paypalCaptureId")]
    public string? PayPalCaptureId { get; set; }
    [JsonPropertyName("paypalRefundIds")]
    public List<string> PayPalRefundIds { get; set; } = new();
}

public sealed class ReconciliationReport
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    [JsonPropertyName("paypalTransactionCount")]
    public int PayPalTransactionCount { get; set; }
    public int EshopOrderCount { get; set; }
    [JsonPropertyName("paypalTransactions")]
    public List<PayPalTransactionRecord> PayPalTransactions { get; set; } = new();
    public List<ReconciliationMatch> Matched { get; set; } = new();
    [JsonPropertyName("paypalOnly")]
    public List<PayPalTransactionRecord> PayPalOnly { get; set; } = new();
    public List<ReconciliationOrderRecord> EshopOnly { get; set; } = new();
}

public static class PaymentAmounts
{
    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIF", "CLP", "DJF", "GNF", "ISK", "JPY", "KMF", "KRW", "PYG", "RWF",
        "UGX", "UYI", "VND", "VUV", "XAF", "XOF", "XPF"
    };

    public static string Format(decimal amount, string currency)
    {
        if (ZeroDecimalCurrencies.Contains(currency))
        {
            return decimal.Round(amount, 0, MidpointRounding.AwayFromZero)
                .ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        }

        return decimal.Round(amount, 2, MidpointRounding.AwayFromZero)
            .ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static decimal Normalize(decimal amount, string currency)
    {
        if (ZeroDecimalCurrencies.Contains(currency))
        {
            return decimal.Round(amount, 0, MidpointRounding.AwayFromZero);
        }

        return decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
    }

    public static bool IsZeroDecimal(string currency) => ZeroDecimalCurrencies.Contains(currency);
}
