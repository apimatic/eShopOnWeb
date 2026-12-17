using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalApiException : Exception
{
    public PayPalApiException(
        int statusCode,
        string? errorName,
        string message,
        IReadOnlyList<string>? issues = null,
        string? debugId = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        Issues = issues ?? Array.Empty<string>();
        DebugId = debugId;
    }

    public int StatusCode { get; }
    public string? ErrorName { get; }
    public IReadOnlyList<string> Issues { get; }
    public string? DebugId { get; }

    public bool HasIssueOrName(string value)
    {
        if (string.Equals(ErrorName, value, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var issue in Issues)
        {
            if (string.Equals(issue, value, StringComparison.OrdinalIgnoreCase) ||
                issue.Contains(value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

public class PayPalMoney
{
    [JsonPropertyName("currency_code")]
    public string CurrencyCode { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;
}

public class PayPalBillingAddress
{
    [JsonPropertyName("address_line_1")]
    public string? AddressLine1 { get; set; }

    [JsonPropertyName("address_line_2")]
    public string? AddressLine2 { get; set; }

    [JsonPropertyName("admin_area_2")]
    public string? City { get; set; }

    [JsonPropertyName("admin_area_1")]
    public string? State { get; set; }

    [JsonPropertyName("postal_code")]
    public string? PostalCode { get; set; }

    [JsonPropertyName("country_code")]
    public string CountryCode { get; set; } = "US";
}

public class PayPalCardSource
{
    [JsonPropertyName("number")]
    public string? Number { get; set; }

    [JsonPropertyName("expiry")]
    public string? Expiry { get; set; }

    [JsonPropertyName("security_code")]
    public string? SecurityCode { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("billing_address")]
    public PayPalBillingAddress? BillingAddress { get; set; }

    [JsonPropertyName("vault_id")]
    public string? VaultId { get; set; }
}

public class PayPalPaymentSource
{
    [JsonPropertyName("card")]
    public PayPalCardSource? Card { get; set; }
}

public class PayPalPurchaseUnit
{
    [JsonPropertyName("reference_id")]
    public string? ReferenceId { get; set; }

    [JsonPropertyName("invoice_id")]
    public string? InvoiceId { get; set; }

    [JsonPropertyName("custom_id")]
    public string? CustomId { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("amount")]
    public PayPalMoney Amount { get; set; } = new();
}

public class PayPalCreateOrderRequest
{
    [JsonPropertyName("intent")]
    public string Intent { get; set; } = "AUTHORIZE";

    [JsonPropertyName("purchase_units")]
    public List<PayPalPurchaseUnit> PurchaseUnits { get; set; } = new();

    [JsonPropertyName("payment_source")]
    public PayPalPaymentSource PaymentSource { get; set; } = new();
}

public class PayPalReauthorizeRequest
{
    [JsonPropertyName("amount")]
    public PayPalMoney? Amount { get; set; }
}

public class PayPalCaptureRequest
{
    [JsonPropertyName("amount")]
    public PayPalMoney? Amount { get; set; }

    [JsonPropertyName("final_capture")]
    public bool FinalCapture { get; set; } = true;
}

public class PayPalRefundRequest
{
    [JsonPropertyName("amount")]
    public PayPalMoney? Amount { get; set; }

    [JsonPropertyName("note_to_payer")]
    public string? NoteToPayer { get; set; }
}

public class PayPalVaultCardRequest
{
    [JsonPropertyName("number")]
    public string Number { get; set; } = string.Empty;

    [JsonPropertyName("expiry")]
    public string Expiry { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("billing_address")]
    public PayPalBillingAddress BillingAddress { get; set; } = new();
}

public class PayPalSetupTokenRequest
{
    [JsonPropertyName("payment_source")]
    public PayPalSetupTokenPaymentSource PaymentSource { get; set; } = new();
}

public class PayPalSetupTokenPaymentSource
{
    [JsonPropertyName("card")]
    public PayPalVaultCardRequest Card { get; set; } = new();
}

public class PayPalTokenPaymentSourceRequest
{
    [JsonPropertyName("payment_source")]
    public PayPalTokenPaymentSource PaymentSource { get; set; } = new();
}

public class PayPalTokenPaymentSource
{
    [JsonPropertyName("token")]
    public PayPalTokenId Token { get; set; } = new();
}

public class PayPalTokenId
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = "SETUP_TOKEN";
}

public class PayPalLink
{
    [JsonPropertyName("href")]
    public string? Href { get; set; }

    [JsonPropertyName("rel")]
    public string? Rel { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }
}

public class PayPalCardResponse
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("last_digits")]
    public string? LastDigits { get; set; }

    [JsonPropertyName("brand")]
    public string? Brand { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("expiry")]
    public string? Expiry { get; set; }
}

public class PayPalPaymentSourceResponse
{
    [JsonPropertyName("card")]
    public PayPalCardResponse? Card { get; set; }
}

public class PayPalAuthorizationDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("amount")]
    public PayPalMoney? Amount { get; set; }

    [JsonPropertyName("expiration_time")]
    public DateTimeOffset? ExpirationTime { get; set; }

    [JsonPropertyName("links")]
    public List<PayPalLink>? Links { get; set; }
}

public class PayPalSellerReceivableBreakdown
{
    [JsonPropertyName("gross_amount")]
    public PayPalMoney? GrossAmount { get; set; }

    [JsonPropertyName("paypal_fee")]
    public PayPalMoney? PayPalFee { get; set; }

    [JsonPropertyName("net_amount")]
    public PayPalMoney? NetAmount { get; set; }
}

public class PayPalSellerPayableBreakdown
{
    [JsonPropertyName("gross_amount")]
    public PayPalMoney? GrossAmount { get; set; }

    [JsonPropertyName("paypal_fee")]
    public PayPalMoney? PayPalFee { get; set; }

    [JsonPropertyName("net_amount")]
    public PayPalMoney? NetAmount { get; set; }

    [JsonPropertyName("total_refunded_amount")]
    public PayPalMoney? TotalRefundedAmount { get; set; }
}

public class PayPalCaptureDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("amount")]
    public PayPalMoney? Amount { get; set; }

    [JsonPropertyName("seller_receivable_breakdown")]
    public PayPalSellerReceivableBreakdown? SellerReceivableBreakdown { get; set; }
}

public class PayPalRefundDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("amount")]
    public PayPalMoney? Amount { get; set; }

    [JsonPropertyName("seller_payable_breakdown")]
    public PayPalSellerPayableBreakdown? SellerPayableBreakdown { get; set; }
}

public class PayPalPaymentCollection
{
    [JsonPropertyName("authorizations")]
    public List<PayPalAuthorizationDto>? Authorizations { get; set; }

    [JsonPropertyName("captures")]
    public List<PayPalCaptureDto>? Captures { get; set; }

    [JsonPropertyName("refunds")]
    public List<PayPalRefundDto>? Refunds { get; set; }
}

public class PayPalPurchaseUnitResponse
{
    [JsonPropertyName("payments")]
    public PayPalPaymentCollection? Payments { get; set; }
}

public class PayPalOrderResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("payment_source")]
    public PayPalPaymentSourceResponse? PaymentSource { get; set; }

    [JsonPropertyName("purchase_units")]
    public List<PayPalPurchaseUnitResponse>? PurchaseUnits { get; set; }

    [JsonPropertyName("links")]
    public List<PayPalLink>? Links { get; set; }
}

public class PayPalCustomerDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
}

public class PayPalPaymentTokenResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("customer")]
    public PayPalCustomerDto? Customer { get; set; }

    [JsonPropertyName("payment_source")]
    public PayPalPaymentSourceResponse? PaymentSource { get; set; }

    [JsonPropertyName("links")]
    public List<PayPalLink>? Links { get; set; }
}

public class PayPalOrderResult
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public decimal? AuthorizedAmount { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public bool RequiresPayerAction { get; set; }
}

public class PayPalAuthorizationResult
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public DateTimeOffset? ExpirationTime { get; set; }
}

public class PayPalCaptureResult
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
}

public class PayPalRefundResult
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public decimal? TotalRefundedAmount { get; set; }
}

public class PayPalVaultResult
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public string? CustomerId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
}
