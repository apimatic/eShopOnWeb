using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

internal sealed class PayPalOrderRequest
{
    [JsonPropertyName("intent")]
    public string Intent { get; set; } = "AUTHORIZE";

    [JsonPropertyName("purchase_units")]
    public List<PayPalPurchaseUnitRequest> PurchaseUnits { get; set; } = new();

    [JsonPropertyName("payment_source")]
    public PayPalPaymentSourceRequest? PaymentSource { get; set; }
}

internal sealed class PayPalPurchaseUnitRequest
{
    [JsonPropertyName("reference_id")]
    public string? ReferenceId { get; set; }

    [JsonPropertyName("invoice_id")]
    public string? InvoiceId { get; set; }

    [JsonPropertyName("custom_id")]
    public string? CustomId { get; set; }

    [JsonPropertyName("amount")]
    public PayPalMoneyRequest Amount { get; set; } = new();
}

internal sealed class PayPalMoneyRequest
{
    [JsonPropertyName("currency_code")]
    public string CurrencyCode { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;
}

internal sealed class PayPalPaymentSourceRequest
{
    [JsonPropertyName("card")]
    public PayPalCardRequest? Card { get; set; }

    [JsonPropertyName("token")]
    public PayPalTokenRequest? Token { get; set; }
}

internal sealed class PayPalCardRequest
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
    public PayPalBillingAddressRequest? BillingAddress { get; set; }

    [JsonPropertyName("vault_id")]
    public string? VaultId { get; set; }
}

internal sealed class PayPalBillingAddressRequest
{
    [JsonPropertyName("address_line_1")]
    public string? AddressLine1 { get; set; }

    [JsonPropertyName("address_line_2")]
    public string? AddressLine2 { get; set; }

    [JsonPropertyName("admin_area_1")]
    public string? AdminArea1 { get; set; }

    [JsonPropertyName("admin_area_2")]
    public string? AdminArea2 { get; set; }

    [JsonPropertyName("postal_code")]
    public string? PostalCode { get; set; }

    [JsonPropertyName("country_code")]
    public string? CountryCode { get; set; }
}

internal sealed class PayPalTokenRequest
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = "SETUP_TOKEN";
}

internal sealed class PayPalSetupTokenRequest
{
    [JsonPropertyName("payment_source")]
    public PayPalPaymentSourceRequest PaymentSource { get; set; } = new();

    [JsonPropertyName("customer")]
    public PayPalCustomerRequest? Customer { get; set; }
}

internal sealed class PayPalCustomerRequest
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
}

internal sealed class PayPalPaymentTokenRequest
{
    [JsonPropertyName("payment_source")]
    public PayPalPaymentSourceRequest PaymentSource { get; set; } = new();
}

internal sealed class PayPalCaptureRequest
{
    [JsonPropertyName("amount")]
    public PayPalMoneyRequest? Amount { get; set; }

    [JsonPropertyName("invoice_id")]
    public string? InvoiceId { get; set; }

    [JsonPropertyName("final_capture")]
    public bool FinalCapture { get; set; } = true;
}

internal sealed class PayPalReauthorizeRequest
{
    [JsonPropertyName("amount")]
    public PayPalMoneyRequest Amount { get; set; } = new();
}

internal sealed class PayPalRefundRequest
{
    [JsonPropertyName("amount")]
    public PayPalMoneyRequest? Amount { get; set; }

    [JsonPropertyName("note_to_payer")]
    public string? NoteToPayer { get; set; }

    [JsonPropertyName("custom_id")]
    public string? CustomId { get; set; }
}

internal sealed class PayPalMoneyResponse
{
    [JsonPropertyName("currency_code")]
    public string? CurrencyCode { get; set; }

    [JsonPropertyName("value")]
    public string? Value { get; set; }
}

internal sealed class PayPalLink
{
    [JsonPropertyName("href")]
    public string? Href { get; set; }

    [JsonPropertyName("rel")]
    public string? Rel { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }
}

internal sealed class PayPalCustomerResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }
}

internal sealed class PayPalCardResponse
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

internal sealed class PayPalPaymentSourceResponse
{
    [JsonPropertyName("card")]
    public PayPalCardResponse? Card { get; set; }
}

internal sealed class PayPalAuthorizationResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("amount")]
    public PayPalMoneyResponse? Amount { get; set; }

    [JsonPropertyName("expiration_time")]
    public string? ExpirationTime { get; set; }

    [JsonPropertyName("create_time")]
    public string? CreateTime { get; set; }

    [JsonPropertyName("update_time")]
    public string? UpdateTime { get; set; }
}

internal sealed class PayPalSellerReceivableBreakdown
{
    [JsonPropertyName("gross_amount")]
    public PayPalMoneyResponse? GrossAmount { get; set; }

    [JsonPropertyName("paypal_fee")]
    public PayPalMoneyResponse? PayPalFee { get; set; }

    [JsonPropertyName("net_amount")]
    public PayPalMoneyResponse? NetAmount { get; set; }
}

internal sealed class PayPalCaptureResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("amount")]
    public PayPalMoneyResponse? Amount { get; set; }

    [JsonPropertyName("seller_receivable_breakdown")]
    public PayPalSellerReceivableBreakdown? SellerReceivableBreakdown { get; set; }

    [JsonPropertyName("invoice_id")]
    public string? InvoiceId { get; set; }

    [JsonPropertyName("custom_id")]
    public string? CustomId { get; set; }
}

internal sealed class PayPalSellerPayableBreakdown
{
    [JsonPropertyName("gross_amount")]
    public PayPalMoneyResponse? GrossAmount { get; set; }

    [JsonPropertyName("paypal_fee")]
    public PayPalMoneyResponse? PayPalFee { get; set; }

    [JsonPropertyName("net_amount")]
    public PayPalMoneyResponse? NetAmount { get; set; }

    [JsonPropertyName("total_refunded_amount")]
    public PayPalMoneyResponse? TotalRefundedAmount { get; set; }
}

internal sealed class PayPalRefundResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("amount")]
    public PayPalMoneyResponse? Amount { get; set; }

    [JsonPropertyName("seller_payable_breakdown")]
    public PayPalSellerPayableBreakdown? SellerPayableBreakdown { get; set; }

    [JsonPropertyName("note_to_payer")]
    public string? NoteToPayer { get; set; }
}

internal sealed class PayPalPaymentsResponse
{
    [JsonPropertyName("authorizations")]
    public List<PayPalAuthorizationResponse>? Authorizations { get; set; }

    [JsonPropertyName("captures")]
    public List<PayPalCaptureResponse>? Captures { get; set; }

    [JsonPropertyName("refunds")]
    public List<PayPalRefundResponse>? Refunds { get; set; }
}

internal sealed class PayPalPurchaseUnitResponse
{
    [JsonPropertyName("payments")]
    public PayPalPaymentsResponse? Payments { get; set; }
}

internal sealed class PayPalOrderResponse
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

internal sealed class PayPalSetupTokenResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("customer")]
    public PayPalCustomerResponse? Customer { get; set; }

    [JsonPropertyName("payment_source")]
    public PayPalPaymentSourceResponse? PaymentSource { get; set; }

    [JsonPropertyName("links")]
    public List<PayPalLink>? Links { get; set; }
}

internal sealed class PayPalPaymentTokenResponse
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("customer")]
    public PayPalCustomerResponse? Customer { get; set; }

    [JsonPropertyName("payment_source")]
    public PayPalPaymentSourceResponse? PaymentSource { get; set; }

    [JsonPropertyName("links")]
    public List<PayPalLink>? Links { get; set; }
}

internal sealed class PayPalTokenResponse
{
    [JsonPropertyName("access_token")]
    public string? AccessToken { get; set; }

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }
}

internal sealed class PayPalTransactionInfoResponse
{
    [JsonPropertyName("transaction_id")]
    public string? TransactionId { get; set; }

    [JsonPropertyName("transaction_status")]
    public string? TransactionStatus { get; set; }

    [JsonPropertyName("transaction_event_code")]
    public string? TransactionEventCode { get; set; }

    [JsonPropertyName("transaction_initiation_date")]
    public string? TransactionInitiationDate { get; set; }

    [JsonPropertyName("transaction_updated_date")]
    public string? TransactionUpdatedDate { get; set; }

    [JsonPropertyName("transaction_amount")]
    public PayPalMoneyResponse? TransactionAmount { get; set; }

    [JsonPropertyName("fee_amount")]
    public PayPalMoneyResponse? FeeAmount { get; set; }

    [JsonPropertyName("invoice_id")]
    public string? InvoiceId { get; set; }

    [JsonPropertyName("custom_field")]
    public string? CustomField { get; set; }

    [JsonPropertyName("custom_id")]
    public string? CustomId { get; set; }

    [JsonPropertyName("paypal_reference_id")]
    public string? PayPalReferenceId { get; set; }

    [JsonPropertyName("paypal_reference_id_type")]
    public string? PayPalReferenceIdType { get; set; }

    [JsonPropertyName("instrument_type")]
    public string? InstrumentType { get; set; }

    [JsonPropertyName("instrument_sub_type")]
    public string? InstrumentSubType { get; set; }
}

internal sealed class PayPalTransactionDetailResponse
{
    [JsonPropertyName("transaction_info")]
    public PayPalTransactionInfoResponse? TransactionInfo { get; set; }
}

internal sealed class PayPalTransactionSearchResponse
{
    [JsonPropertyName("transaction_details")]
    public List<PayPalTransactionDetailResponse>? TransactionDetails { get; set; }

    [JsonPropertyName("page")]
    public int Page { get; set; }

    [JsonPropertyName("total_items")]
    public int TotalItems { get; set; }

    [JsonPropertyName("total_pages")]
    public int TotalPages { get; set; }
}

internal sealed class PayPalErrorResponse
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("debug_id")]
    public string? DebugId { get; set; }

    [JsonPropertyName("details")]
    public List<PayPalErrorDetailResponse>? Details { get; set; }
}

internal sealed class PayPalErrorDetailResponse
{
    [JsonPropertyName("issue")]
    public string? Issue { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("field")]
    public string? Field { get; set; }
}
