using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

internal class PayPalTokenResponse
{
    [JsonPropertyName("access_token")]
    public string AccessToken { get; set; } = string.Empty;

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }
}

internal class PayPalErrorResponse
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("debug_id")]
    public string? DebugId { get; set; }

    [JsonPropertyName("details")]
    public List<PayPalErrorDetail>? Details { get; set; }
}

internal class PayPalErrorDetail
{
    [JsonPropertyName("issue")]
    public string? Issue { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("field")]
    public string? Field { get; set; }
}

internal class MoneyDto
{
    [JsonPropertyName("currency_code")]
    public string CurrencyCode { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;
}

internal class LinkDto
{
    [JsonPropertyName("href")]
    public string Href { get; set; } = string.Empty;

    [JsonPropertyName("rel")]
    public string Rel { get; set; } = string.Empty;

    [JsonPropertyName("method")]
    public string? Method { get; set; }
}

internal class CreateOrderRequest
{
    [JsonPropertyName("intent")]
    public string Intent { get; set; } = "AUTHORIZE";

    [JsonPropertyName("purchase_units")]
    public List<PurchaseUnitRequest> PurchaseUnits { get; set; } = new();
}

internal class PurchaseUnitRequest
{
    [JsonPropertyName("reference_id")]
    public string ReferenceId { get; set; } = string.Empty;

    [JsonPropertyName("custom_id")]
    public string CustomId { get; set; } = string.Empty;

    [JsonPropertyName("invoice_id")]
    public string InvoiceId { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public MoneyDto Amount { get; set; } = new();
}

internal class AuthorizeOrderRequest
{
    [JsonPropertyName("payment_source")]
    public PaymentSourceRequest PaymentSource { get; set; } = new();
}

internal class PaymentSourceRequest
{
    [JsonPropertyName("card")]
    public CardSourceRequest Card { get; set; } = new();
}

internal class CardSourceRequest
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("number")]
    public string? Number { get; set; }

    [JsonPropertyName("expiry")]
    public string? Expiry { get; set; }

    [JsonPropertyName("security_code")]
    public string? SecurityCode { get; set; }

    [JsonPropertyName("billing_address")]
    public BillingAddressDto? BillingAddress { get; set; }

    [JsonPropertyName("vault_id")]
    public string? VaultId { get; set; }
}

internal class BillingAddressDto
{
    [JsonPropertyName("address_line_1")]
    public string AddressLine1 { get; set; } = string.Empty;

    [JsonPropertyName("address_line_2")]
    public string? AddressLine2 { get; set; }

    [JsonPropertyName("admin_area_2")]
    public string City { get; set; } = string.Empty;

    [JsonPropertyName("admin_area_1")]
    public string State { get; set; } = string.Empty;

    [JsonPropertyName("postal_code")]
    public string PostalCode { get; set; } = string.Empty;

    [JsonPropertyName("country_code")]
    public string CountryCode { get; set; } = "US";
}

internal class CaptureRequest
{
    [JsonPropertyName("amount")]
    public MoneyDto? Amount { get; set; }

    [JsonPropertyName("final_capture")]
    public bool? FinalCapture { get; set; }
}

internal class ReauthorizeRequest
{
    [JsonPropertyName("amount")]
    public MoneyDto? Amount { get; set; }
}

internal class RefundRequest
{
    [JsonPropertyName("amount")]
    public MoneyDto? Amount { get; set; }

    [JsonPropertyName("custom_id")]
    public string? CustomId { get; set; }

    [JsonPropertyName("invoice_id")]
    public string? InvoiceId { get; set; }

    [JsonPropertyName("note_to_payer")]
    public string? NoteToPayer { get; set; }
}

internal class PaymentTokenRequest
{
    [JsonPropertyName("customer")]
    public CustomerRequest Customer { get; set; } = new();

    [JsonPropertyName("payment_source")]
    public VaultPaymentSourceRequest PaymentSource { get; set; } = new();
}

internal class CustomerRequest
{
    [JsonPropertyName("merchant_customer_id")]
    public string MerchantCustomerId { get; set; } = string.Empty;
}

internal class VaultPaymentSourceRequest
{
    [JsonPropertyName("card")]
    public CardSourceRequest Card { get; set; } = new();
}

internal class CreateOrderResponse
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("links")]
    public List<LinkDto>? Links { get; set; }
}

internal class OrderAuthorizeResponse
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("payment_source")]
    public PaymentSourceResponse? PaymentSource { get; set; }

    [JsonPropertyName("purchase_units")]
    public List<PurchaseUnitResponse>? PurchaseUnits { get; set; }

    [JsonPropertyName("links")]
    public List<LinkDto>? Links { get; set; }
}

internal class PurchaseUnitResponse
{
    [JsonPropertyName("payments")]
    public PaymentsResponse? Payments { get; set; }
}

internal class PaymentsResponse
{
    [JsonPropertyName("authorizations")]
    public List<AuthorizationResponse>? Authorizations { get; set; }

    [JsonPropertyName("captures")]
    public List<CaptureResponse>? Captures { get; set; }

    [JsonPropertyName("refunds")]
    public List<RefundResponse>? Refunds { get; set; }
}

internal class PaymentSourceResponse
{
    [JsonPropertyName("card")]
    public CardResponse? Card { get; set; }
}

internal class CardResponse
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("last_digits")]
    public string? LastDigits { get; set; }

    [JsonPropertyName("brand")]
    public string? Brand { get; set; }

    [JsonPropertyName("expiry")]
    public string? Expiry { get; set; }
}

internal class AuthorizationResponse
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public MoneyDto? Amount { get; set; }

    [JsonPropertyName("expiration_time")]
    public DateTimeOffset? ExpirationTime { get; set; }

    [JsonPropertyName("create_time")]
    public DateTimeOffset? CreateTime { get; set; }

    [JsonPropertyName("update_time")]
    public DateTimeOffset? UpdateTime { get; set; }

    [JsonPropertyName("links")]
    public List<LinkDto>? Links { get; set; }
}

internal class CaptureResponse
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public MoneyDto? Amount { get; set; }

    [JsonPropertyName("seller_receivable_breakdown")]
    public SellerReceivableBreakdown? SellerReceivableBreakdown { get; set; }

    [JsonPropertyName("final_capture")]
    public bool? FinalCapture { get; set; }
}

internal class SellerReceivableBreakdown
{
    [JsonPropertyName("gross_amount")]
    public MoneyDto? GrossAmount { get; set; }

    [JsonPropertyName("paypal_fee")]
    public MoneyDto? PayPalFee { get; set; }

    [JsonPropertyName("net_amount")]
    public MoneyDto? NetAmount { get; set; }
}

internal class RefundResponse
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; set; } = string.Empty;

    [JsonPropertyName("amount")]
    public MoneyDto? Amount { get; set; }

    [JsonPropertyName("seller_payable_breakdown")]
    public SellerPayableBreakdown? SellerPayableBreakdown { get; set; }
}

internal class SellerPayableBreakdown
{
    [JsonPropertyName("gross_amount")]
    public MoneyDto? GrossAmount { get; set; }

    [JsonPropertyName("paypal_fee")]
    public MoneyDto? PayPalFee { get; set; }

    [JsonPropertyName("net_amount")]
    public MoneyDto? NetAmount { get; set; }

    [JsonPropertyName("total_refunded_amount")]
    public MoneyDto? TotalRefundedAmount { get; set; }
}

internal class PaymentTokenResponse
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("payment_source")]
    public PaymentSourceResponse? PaymentSource { get; set; }
}

internal class TransactionsResponse
{
    [JsonPropertyName("transaction_details")]
    public List<TransactionDetail>? TransactionDetails { get; set; }

    [JsonPropertyName("total_items")]
    public int TotalItems { get; set; }

    [JsonPropertyName("total_pages")]
    public int TotalPages { get; set; }

    [JsonPropertyName("page")]
    public int Page { get; set; }
}

internal class TransactionDetail
{
    [JsonPropertyName("transaction_info")]
    public TransactionInfo? TransactionInfo { get; set; }
}

internal class TransactionInfo
{
    [JsonPropertyName("transaction_id")]
    public string TransactionId { get; set; } = string.Empty;

    [JsonPropertyName("paypal_reference_id")]
    public string? PayPalReferenceId { get; set; }

    [JsonPropertyName("paypal_reference_id_type")]
    public string? PayPalReferenceIdType { get; set; }

    [JsonPropertyName("transaction_event_code")]
    public string? TransactionEventCode { get; set; }

    [JsonPropertyName("transaction_initiation_date")]
    public DateTimeOffset? TransactionInitiationDate { get; set; }

    [JsonPropertyName("transaction_amount")]
    public MoneyDto? TransactionAmount { get; set; }

    [JsonPropertyName("fee_amount")]
    public MoneyDto? FeeAmount { get; set; }

    [JsonPropertyName("transaction_status")]
    public string? TransactionStatus { get; set; }

    [JsonPropertyName("custom_field")]
    public string? CustomField { get; set; }

    [JsonPropertyName("invoice_id")]
    public string? InvoiceId { get; set; }

    [JsonPropertyName("transaction_subject")]
    public string? TransactionSubject { get; set; }

    [JsonPropertyName("transaction_note")]
    public string? TransactionNote { get; set; }
}
