using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class BillingAddressDto
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }

    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? Street { get; set; }
    public string? Town { get; set; }
    public string? Region { get; set; }
    public string? ZipCode { get; set; }
    public string? Zip { get; set; }
    public string? Country { get; set; }
    public string? address_line_1 { get; set; }
    public string? address_line_2 { get; set; }
    public string? postal_code { get; set; }
    public string? country_code { get; set; }
    public string? admin_area_1 { get; set; }
    public string? admin_area_2 { get; set; }

    public PayPalBillingAddress ToPayPal()
    {
        var line1 = FirstNonEmpty(AddressLine1, Line1, Street, address_line_1);
        var line2 = FirstNonEmpty(AddressLine2, Line2, address_line_2);
        var city = FirstNonEmpty(City, Town, admin_area_2);
        var state = FirstNonEmpty(State, Region, admin_area_1);
        var postal = FirstNonEmpty(PostalCode, ZipCode, Zip, postal_code);
        var country = NormalizeCountryCode(FirstNonEmpty(CountryCode, Country, country_code));

        return new PayPalBillingAddress
        {
            AddressLine1 = line1,
            AddressLine2 = line2,
            City = city,
            State = state,
            PostalCode = postal,
            CountryCode = country
        };
    }

    public static PayPalBillingAddress Default()
    {
        return new PayPalBillingAddress
        {
            AddressLine1 = "123 Main St",
            City = "San Jose",
            State = "CA",
            PostalCode = "95131",
            CountryCode = "US"
        };
    }

    public static PayPalBillingAddress FromOrderAddress(Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address? address)
    {
        if (address is null)
        {
            return Default();
        }

        return new PayPalBillingAddress
        {
            AddressLine1 = string.IsNullOrWhiteSpace(address.Street) ? "123 Main St" : address.Street,
            City = string.IsNullOrWhiteSpace(address.City) ? "San Jose" : address.City,
            State = string.IsNullOrWhiteSpace(address.State) ? "CA" : address.State,
            PostalCode = string.IsNullOrWhiteSpace(address.ZipCode) ? "95131" : address.ZipCode,
            CountryCode = NormalizeCountryCode(address.Country)
        };
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
    }

    private static string NormalizeCountryCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "US";
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 2)
        {
            return trimmed.ToUpperInvariant();
        }

        return trimmed.ToLowerInvariant() switch
        {
            "united states" or "united states of america" or "usa" => "US",
            "canada" => "CA",
            "united kingdom" or "great britain" or "uk" => "GB",
            "germany" => "DE",
            "france" => "FR",
            "australia" => "AU",
            _ => trimmed.Length >= 2 ? trimmed[..2].ToUpperInvariant() : "US"
        };
    }
}

public class CardDetailsDto
{
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? HolderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Pan { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? ExpirationDate { get; set; }
    public string? Exp { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Cvv2 { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }
    public string? cardholder_name { get; set; }
    public string? holder_name { get; set; }
    public string? card_number { get; set; }
    public string? expiration_date { get; set; }
    public string? security_code { get; set; }
    public BillingAddressDto? billing_address { get; set; }

    public PayPalCardDetails ToPayPalCard(PayPalBillingAddress? fallbackBillingAddress = null)
    {
        var name = FirstNonEmpty(Name, CardholderName, HolderName, cardholder_name, holder_name) ?? "Cardholder";
        var rawNumber = FirstNonEmpty(Number, CardNumber, Pan, card_number);
        if (string.IsNullOrWhiteSpace(rawNumber))
        {
            throw new PaymentOperationException(400, "INVALID_CARD_DETAILS", "Card number is required.");
        }

        var digits = new string(rawNumber.Where(char.IsDigit).ToArray());
        if (digits.Length < 13 || digits.Length > 19)
        {
            throw new PaymentOperationException(400, "INVALID_CARD_DETAILS", "Card number is invalid.");
        }

        var rawExpiry = FirstNonEmpty(Expiry, Expiration, ExpirationDate, Exp, expiration_date);
        var expiry = NormalizeExpiry(rawExpiry);

        var rawSecurityCode = FirstNonEmpty(SecurityCode, Cvv, Cvc, Cvv2, security_code);
        var securityCode = new string((rawSecurityCode ?? string.Empty).Where(char.IsDigit).ToArray());
        if (securityCode.Length < 3 || securityCode.Length > 4)
        {
            throw new PaymentOperationException(400, "INVALID_CARD_DETAILS", "Card security code is invalid.");
        }

        return new PayPalCardDetails
        {
            Name = name,
            Number = digits,
            Expiry = expiry,
            SecurityCode = securityCode,
            BillingAddress = (BillingAddress ?? billing_address)?.ToPayPal() ?? fallbackBillingAddress ?? BillingAddressDto.Default()
        };
    }

    public static string NormalizeExpiry(string? rawExpiry)
    {
        if (string.IsNullOrWhiteSpace(rawExpiry))
        {
            throw new PaymentOperationException(400, "INVALID_CARD_DETAILS", "Card expiry is required.");
        }

        var trimmed = rawExpiry.Trim();
        string? yearPart = null;
        string? monthPart = null;

        if (trimmed.Contains('/') || trimmed.Contains('-'))
        {
            var parts = trimmed.Split(new[] { '/', '-' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
            {
                throw new PaymentOperationException(400, "INVALID_CARD_DETAILS", "Card expiry must be in YYYY-MM or MM/YYYY format.");
            }

            if (parts[0].Length == 4)
            {
                yearPart = parts[0];
                monthPart = parts[1];
            }
            else
            {
                monthPart = parts[0];
                yearPart = parts[1];
            }
        }
        else if (trimmed.Length == 6 && trimmed.All(char.IsDigit))
        {
            yearPart = trimmed[..4];
            monthPart = trimmed[4..];
        }
        else if (trimmed.Length == 4 && trimmed.All(char.IsDigit))
        {
            monthPart = trimmed[..2];
            yearPart = trimmed[2..];
        }
        else
        {
            throw new PaymentOperationException(400, "INVALID_CARD_DETAILS", "Card expiry must be in YYYY-MM or MM/YYYY format.");
        }

        if (!int.TryParse(monthPart, NumberStyles.None, CultureInfo.InvariantCulture, out var month) ||
            month < 1 || month > 12)
        {
            throw new PaymentOperationException(400, "INVALID_CARD_DETAILS", "Card expiry month is invalid.");
        }

        if (!int.TryParse(yearPart, NumberStyles.None, CultureInfo.InvariantCulture, out var year))
        {
            throw new PaymentOperationException(400, "INVALID_CARD_DETAILS", "Card expiry year is invalid.");
        }

        if (year < 100)
        {
            year += 2000;
        }

        if (year < 2000 || year > 9999)
        {
            throw new PaymentOperationException(400, "INVALID_CARD_DETAILS", "Card expiry year is invalid.");
        }

        return $"{year:D4}-{month:D2}";
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
    }
}

public class OrderItemInput
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class CreateOrderInput
{
    public List<OrderItemInput> Items { get; set; } = new();
    public Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate.Address? ShippingAddress { get; set; }
}

public class PayOrderInput
{
    public int? PaymentMethodId { get; set; }
    public CardDetailsDto? Card { get; set; }
}

public class RefundInput
{
    public decimal? Amount { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? NoteToPayer { get; set; }
}

public class RefundView
{
    [JsonPropertyName("refundId")]
    public string RefundId { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("currency")]
    public string Currency { get; set; } = string.Empty;

    [JsonPropertyName("idempotencyKey")]
    public string IdempotencyKey { get; set; } = string.Empty;

    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; set; }

    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }

    [JsonPropertyName("netAmount")]
    public decimal? NetAmount { get; set; }
}

public class PaymentView
{
    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("paymentStatus")]
    public string PaymentStatus { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("currency")]
    public string Currency { get; set; } = string.Empty;

    [JsonPropertyName("payPalOrderId")]
    public string? PayPalOrderId { get; set; }

    [JsonPropertyName("authorizationId")]
    public string? AuthorizationId { get; set; }

    [JsonPropertyName("authorizationStatus")]
    public string? AuthorizationStatus { get; set; }

    [JsonPropertyName("authorizationExpiresAt")]
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    [JsonPropertyName("authorizedAt")]
    public DateTimeOffset? AuthorizedAt { get; set; }

    [JsonPropertyName("captureId")]
    public string? CaptureId { get; set; }

    [JsonPropertyName("captureStatus")]
    public string? CaptureStatus { get; set; }

    [JsonPropertyName("capturedAmount")]
    public decimal? CapturedAmount { get; set; }

    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }

    [JsonPropertyName("fee")]
    public decimal? Fee => PayPalFee;

    [JsonPropertyName("netAmount")]
    public decimal? NetAmount { get; set; }

    [JsonPropertyName("netProceeds")]
    public decimal? NetProceeds => NetAmount;

    [JsonPropertyName("capturedAt")]
    public DateTimeOffset? CapturedAt { get; set; }

    [JsonPropertyName("cancelledAt")]
    public DateTimeOffset? CancelledAt { get; set; }

    [JsonPropertyName("refundedAmount")]
    public decimal RefundedAmount { get; set; }

    [JsonPropertyName("remainingRefundableAmount")]
    public decimal RemainingRefundableAmount { get; set; }

    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }

    [JsonPropertyName("refunds")]
    public List<RefundView> Refunds { get; set; } = new();
}

public class OrderItemView
{
    [JsonPropertyName("catalogItemId")]
    public int CatalogItemId { get; set; }

    [JsonPropertyName("productName")]
    public string ProductName { get; set; } = string.Empty;

    [JsonPropertyName("unitPrice")]
    public decimal UnitPrice { get; set; }

    [JsonPropertyName("quantity")]
    public int Quantity { get; set; }
}

public class OrderPaymentView
{
    [JsonPropertyName("orderId")]
    public int OrderId { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("orderStatus")]
    public string OrderStatus { get; set; } = string.Empty;

    [JsonPropertyName("paymentStatus")]
    public string PaymentStatus { get; set; } = string.Empty;

    [JsonPropertyName("total")]
    public decimal Total { get; set; }

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("currency")]
    public string Currency { get; set; } = string.Empty;

    [JsonPropertyName("orderDate")]
    public DateTimeOffset OrderDate { get; set; }

    [JsonPropertyName("items")]
    public List<OrderItemView> Items { get; set; } = new();

    [JsonPropertyName("payment")]
    public PaymentView? Payment { get; set; }

    [JsonPropertyName("authorizationId")]
    public string? AuthorizationId { get; set; }

    [JsonPropertyName("authorizationStatus")]
    public string? AuthorizationStatus { get; set; }

    [JsonPropertyName("authorizationExpiresAt")]
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }

    [JsonPropertyName("captureId")]
    public string? CaptureId { get; set; }

    [JsonPropertyName("captureStatus")]
    public string? CaptureStatus { get; set; }

    [JsonPropertyName("capturedAmount")]
    public decimal? CapturedAmount { get; set; }

    [JsonPropertyName("paypalFee")]
    public decimal? PayPalFee { get; set; }

    [JsonPropertyName("fee")]
    public decimal? Fee => PayPalFee;

    [JsonPropertyName("netAmount")]
    public decimal? NetAmount { get; set; }

    [JsonPropertyName("netProceeds")]
    public decimal? NetProceeds => NetAmount;

    [JsonPropertyName("refundedAmount")]
    public decimal RefundedAmount { get; set; }

    [JsonPropertyName("remainingRefundableAmount")]
    public decimal RemainingRefundableAmount { get; set; }
}

public class RefundResult
{
    [JsonPropertyName("refundId")]
    public string RefundId { get; set; } = string.Empty;

    [JsonPropertyName("orderId")]
    public int OrderId { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("refundStatus")]
    public string RefundStatus { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public decimal Amount { get; set; }

    [JsonPropertyName("currency")]
    public string Currency { get; set; } = string.Empty;

    [JsonPropertyName("totalRefundedAmount")]
    public decimal TotalRefundedAmount { get; set; }

    [JsonPropertyName("remainingRefundableAmount")]
    public decimal RemainingRefundableAmount { get; set; }

    [JsonPropertyName("idempotencyKey")]
    public string IdempotencyKey { get; set; } = string.Empty;

    [JsonPropertyName("payment")]
    public PaymentView? Payment { get; set; }
}

public class SavedCardView
{
    [JsonPropertyName("paymentMethodId")]
    public int PaymentMethodId { get; set; }

    [JsonPropertyName("id")]
    public int Id => PaymentMethodId;

    [JsonPropertyName("brand")]
    public string Brand { get; set; } = string.Empty;

    [JsonPropertyName("last4")]
    public string Last4 { get; set; } = string.Empty;

    [JsonPropertyName("lastDigits")]
    public string LastDigits => Last4;

    [JsonPropertyName("expiry")]
    public string Expiry { get; set; } = string.Empty;

    [JsonPropertyName("alias")]
    public string Alias { get; set; } = string.Empty;
}

public class PayPalTransactionView
{
    [JsonPropertyName("transactionId")]
    public string? TransactionId { get; set; }

    [JsonPropertyName("payPalReferenceId")]
    public string? PayPalReferenceId { get; set; }

    [JsonPropertyName("payPalReferenceIdType")]
    public string? PayPalReferenceIdType { get; set; }

    [JsonPropertyName("eventCode")]
    public string? EventCode { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("amount")]
    public decimal? Amount { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("feeAmount")]
    public decimal? FeeAmount { get; set; }

    [JsonPropertyName("initiationDate")]
    public string? InitiationDate { get; set; }

    [JsonPropertyName("updatedDate")]
    public string? UpdatedDate { get; set; }

    [JsonPropertyName("invoiceId")]
    public string? InvoiceId { get; set; }

    [JsonPropertyName("customField")]
    public string? CustomField { get; set; }

    [JsonPropertyName("matchedOrderId")]
    public int? MatchedOrderId { get; set; }

    [JsonPropertyName("matched")]
    public bool Matched => MatchedOrderId.HasValue;

    [JsonPropertyName("reconciliationStatus")]
    public string ReconciliationStatus => MatchedOrderId.HasValue ? "Matched" : "PayPalOnly";
}

public class EshopOrderReconciliationView
{
    [JsonPropertyName("orderId")]
    public int OrderId { get; set; }

    [JsonPropertyName("buyerId")]
    public string BuyerId { get; set; } = string.Empty;

    [JsonPropertyName("orderDate")]
    public DateTimeOffset OrderDate { get; set; }

    [JsonPropertyName("orderStatus")]
    public string OrderStatus { get; set; } = string.Empty;

    [JsonPropertyName("paymentStatus")]
    public string PaymentStatus { get; set; } = string.Empty;

    [JsonPropertyName("total")]
    public decimal Total { get; set; }

    [JsonPropertyName("currency")]
    public string Currency { get; set; } = string.Empty;

    [JsonPropertyName("payPalOrderId")]
    public string? PayPalOrderId { get; set; }

    [JsonPropertyName("authorizationId")]
    public string? AuthorizationId { get; set; }

    [JsonPropertyName("captureId")]
    public string? CaptureId { get; set; }

    [JsonPropertyName("refundIds")]
    public List<string> RefundIds { get; set; } = new();

    [JsonPropertyName("matchedPayPalTransactionIds")]
    public List<string> MatchedPayPalTransactionIds { get; set; } = new();

    [JsonPropertyName("matched")]
    public bool Matched => MatchedPayPalTransactionIds.Count > 0;

    [JsonPropertyName("reconciliationStatus")]
    public string ReconciliationStatus => MatchedPayPalTransactionIds.Count > 0 ? "Matched" : "EshopOnly";
}

public class ReconciliationReport
{
    [JsonPropertyName("from")]
    public DateTimeOffset From { get; set; }

    [JsonPropertyName("to")]
    public DateTimeOffset To { get; set; }

    [JsonPropertyName("paypalTransactions")]
    public List<PayPalTransactionView> PayPalTransactions { get; set; } = new();

    [JsonPropertyName("transactions")]
    public List<PayPalTransactionView> Transactions => PayPalTransactions;

    [JsonPropertyName("eshopOrders")]
    public List<EshopOrderReconciliationView> EshopOrders { get; set; } = new();

    [JsonPropertyName("orders")]
    public List<EshopOrderReconciliationView> Orders => EshopOrders;

    [JsonPropertyName("unmatchedPayPalTransactions")]
    public List<PayPalTransactionView> UnmatchedPayPalTransactions { get; set; } = new();

    [JsonPropertyName("unmatchedEshopOrders")]
    public List<EshopOrderReconciliationView> UnmatchedEshopOrders { get; set; } = new();

    [JsonPropertyName("summary")]
    public ReconciliationSummary Summary { get; set; } = new();
}

public class ReconciliationSummary
{
    [JsonPropertyName("paypalTransactionCount")]
    public int PayPalTransactionCount { get; set; }

    [JsonPropertyName("eshopOrderCount")]
    public int EshopOrderCount { get; set; }

    [JsonPropertyName("matchedCount")]
    public int MatchedCount { get; set; }

    [JsonPropertyName("paypalOnlyCount")]
    public int PayPalOnlyCount { get; set; }

    [JsonPropertyName("eshopOnlyCount")]
    public int EshopOnlyCount { get; set; }
}
