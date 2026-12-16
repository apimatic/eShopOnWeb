using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.PayPal;

internal class MoneyDto
{
    [JsonPropertyName("currency_code")]
    public string? CurrencyCode { get; set; }

    [JsonPropertyName("value")]
    public string? Value { get; set; }
}

internal class ErrorResponseDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("debug_id")]
    public string? DebugId { get; set; }

    [JsonPropertyName("details")]
    public List<ErrorDetailDto>? Details { get; set; }
}

internal class ErrorDetailDto
{
    [JsonPropertyName("field")]
    public string? Field { get; set; }

    [JsonPropertyName("issue")]
    public string? Issue { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }
}

internal class OAuthTokenResponseDto
{
    [JsonPropertyName("access_token")]
    public string? AccessToken { get; set; }

    [JsonPropertyName("token_type")]
    public string? TokenType { get; set; }

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }
}

internal class LinkDto
{
    [JsonPropertyName("href")]
    public string? Href { get; set; }

    [JsonPropertyName("rel")]
    public string? Rel { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }
}

internal class AddressDto
{
    [JsonPropertyName("address_line_1")]
    public string? AddressLine1 { get; set; }

    [JsonPropertyName("address_line_2")]
    public string? AddressLine2 { get; set; }

    [JsonPropertyName("admin_area_2")]
    public string? AdminArea2 { get; set; }

    [JsonPropertyName("admin_area_1")]
    public string? AdminArea1 { get; set; }

    [JsonPropertyName("postal_code")]
    public string? PostalCode { get; set; }

    [JsonPropertyName("country_code")]
    public string? CountryCode { get; set; }
}

internal class StoredCredentialDto
{
    [JsonPropertyName("payment_initiator")]
    public string PaymentInitiator { get; set; } = "CUSTOMER";

    [JsonPropertyName("payment_type")]
    public string PaymentType { get; set; } = "ONE_TIME";

    [JsonPropertyName("usage")]
    public string? Usage { get; set; }
}

internal class CardSourceDto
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
    public AddressDto? BillingAddress { get; set; }

    [JsonPropertyName("vault_id")]
    public string? VaultId { get; set; }

    [JsonPropertyName("stored_credential")]
    public StoredCredentialDto? StoredCredential { get; set; }
}

internal class CreateOrderRequestDto
{
    [JsonPropertyName("intent")]
    public string Intent { get; set; } = "AUTHORIZE";

    [JsonPropertyName("purchase_units")]
    public List<PurchaseUnitRequestDto> PurchaseUnits { get; set; } = new();
}

internal class PurchaseUnitRequestDto
{
    [JsonPropertyName("amount")]
    public MoneyDto Amount { get; set; } = new();

    [JsonPropertyName("custom_id")]
    public string? CustomId { get; set; }

    [JsonPropertyName("invoice_id")]
    public string? InvoiceId { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }
}

internal class AuthorizeOrderRequestDto
{
    [JsonPropertyName("payment_source")]
    public AuthorizePaymentSourceDto PaymentSource { get; set; } = new();
}

internal class AuthorizePaymentSourceDto
{
    [JsonPropertyName("card")]
    public CardSourceDto Card { get; set; } = new();
}

internal class OrderResponseDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("payment_source")]
    public PaymentSourceResponseDto? PaymentSource { get; set; }

    [JsonPropertyName("purchase_units")]
    public List<PurchaseUnitDto>? PurchaseUnits { get; set; }

    [JsonPropertyName("links")]
    public List<LinkDto>? Links { get; set; }
}

internal class PaymentSourceResponseDto
{
    [JsonPropertyName("card")]
    public CardResponseDto? Card { get; set; }
}

internal class CardResponseDto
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

internal class PurchaseUnitDto
{
    [JsonPropertyName("payments")]
    public PaymentsDto? Payments { get; set; }
}

internal class PaymentsDto
{
    [JsonPropertyName("authorizations")]
    public List<AuthorizationDto>? Authorizations { get; set; }

    [JsonPropertyName("captures")]
    public List<CaptureDto>? Captures { get; set; }

    [JsonPropertyName("refunds")]
    public List<RefundDto>? Refunds { get; set; }
}

internal class AuthorizationDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("amount")]
    public MoneyDto? Amount { get; set; }

    [JsonPropertyName("invoice_id")]
    public string? InvoiceId { get; set; }

    [JsonPropertyName("custom_id")]
    public string? CustomId { get; set; }

    [JsonPropertyName("expiration_time")]
    public string? ExpirationTime { get; set; }

    [JsonPropertyName("create_time")]
    public string? CreateTime { get; set; }

    [JsonPropertyName("update_time")]
    public string? UpdateTime { get; set; }

    [JsonPropertyName("links")]
    public List<LinkDto>? Links { get; set; }
}

internal class CaptureDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("amount")]
    public MoneyDto? Amount { get; set; }

    [JsonPropertyName("invoice_id")]
    public string? InvoiceId { get; set; }

    [JsonPropertyName("custom_id")]
    public string? CustomId { get; set; }

    [JsonPropertyName("final_capture")]
    public bool FinalCapture { get; set; }

    [JsonPropertyName("seller_receivable_breakdown")]
    public SellerReceivableBreakdownDto? SellerReceivableBreakdown { get; set; }

    [JsonPropertyName("create_time")]
    public string? CreateTime { get; set; }

    [JsonPropertyName("update_time")]
    public string? UpdateTime { get; set; }

    [JsonPropertyName("links")]
    public List<LinkDto>? Links { get; set; }
}

internal class SellerReceivableBreakdownDto
{
    [JsonPropertyName("gross_amount")]
    public MoneyDto? GrossAmount { get; set; }

    [JsonPropertyName("paypal_fee")]
    public MoneyDto? PayPalFee { get; set; }

    [JsonPropertyName("net_amount")]
    public MoneyDto? NetAmount { get; set; }
}

internal class RefundDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("amount")]
    public MoneyDto? Amount { get; set; }

    [JsonPropertyName("invoice_id")]
    public string? InvoiceId { get; set; }

    [JsonPropertyName("custom_id")]
    public string? CustomId { get; set; }

    [JsonPropertyName("seller_payable_breakdown")]
    public SellerPayableBreakdownDto? SellerPayableBreakdown { get; set; }

    [JsonPropertyName("create_time")]
    public string? CreateTime { get; set; }

    [JsonPropertyName("update_time")]
    public string? UpdateTime { get; set; }

    [JsonPropertyName("links")]
    public List<LinkDto>? Links { get; set; }
}

internal class SellerPayableBreakdownDto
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

internal class CaptureRequestDto
{
    [JsonPropertyName("amount")]
    public MoneyDto? Amount { get; set; }

    [JsonPropertyName("final_capture")]
    public bool FinalCapture { get; set; } = true;

    [JsonPropertyName("invoice_id")]
    public string? InvoiceId { get; set; }
}

internal class ReauthorizeRequestDto
{
    [JsonPropertyName("amount")]
    public MoneyDto Amount { get; set; } = new();
}

internal class RefundRequestDto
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

internal class VaultPaymentTokenRequestDto
{
    [JsonPropertyName("customer")]
    public VaultCustomerDto Customer { get; set; } = new();

    [JsonPropertyName("payment_source")]
    public VaultPaymentSourceDto PaymentSource { get; set; } = new();
}

internal class VaultCustomerDto
{
    [JsonPropertyName("merchant_customer_id")]
    public string MerchantCustomerId { get; set; } = string.Empty;
}

internal class VaultPaymentSourceDto
{
    [JsonPropertyName("card")]
    public VaultCardDto Card { get; set; } = new();
}

internal class VaultCardDto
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
    public AddressDto? BillingAddress { get; set; }
}

internal class VaultPaymentTokenResponseDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("customer")]
    public VaultCustomerResponseDto? Customer { get; set; }

    [JsonPropertyName("payment_source")]
    public VaultPaymentSourceResponseDto? PaymentSource { get; set; }

    [JsonPropertyName("links")]
    public List<LinkDto>? Links { get; set; }
}

internal class VaultCustomerResponseDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("merchant_customer_id")]
    public string? MerchantCustomerId { get; set; }
}

internal class VaultPaymentSourceResponseDto
{
    [JsonPropertyName("card")]
    public VaultCardResponseDto? Card { get; set; }
}

internal class VaultCardResponseDto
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

internal class TransactionSearchResponseDto
{
    [JsonPropertyName("transaction_details")]
    public List<TransactionDetailDto>? TransactionDetails { get; set; }

    [JsonPropertyName("total_items")]
    public int TotalItems { get; set; }

    [JsonPropertyName("total_pages")]
    public int TotalPages { get; set; }

    [JsonPropertyName("page")]
    public int Page { get; set; }
}

internal class TransactionDetailDto
{
    [JsonPropertyName("transaction_info")]
    public TransactionInfoDto? TransactionInfo { get; set; }
}

internal class TransactionInfoDto
{
    [JsonPropertyName("transaction_id")]
    public string? TransactionId { get; set; }

    [JsonPropertyName("paypal_reference_id")]
    public string? PayPalReferenceId { get; set; }

    [JsonPropertyName("paypal_reference_id_type")]
    public string? PayPalReferenceIdType { get; set; }

    [JsonPropertyName("transaction_event_code")]
    public string? TransactionEventCode { get; set; }

    [JsonPropertyName("transaction_initiation_date")]
    public string? TransactionInitiationDate { get; set; }

    [JsonPropertyName("transaction_updated_date")]
    public string? TransactionUpdatedDate { get; set; }

    [JsonPropertyName("transaction_amount")]
    public MoneyDto? TransactionAmount { get; set; }

    [JsonPropertyName("fee_amount")]
    public MoneyDto? FeeAmount { get; set; }

    [JsonPropertyName("transaction_status")]
    public string? TransactionStatus { get; set; }

    [JsonPropertyName("invoice_id")]
    public string? InvoiceId { get; set; }

    [JsonPropertyName("custom_field")]
    public string? CustomField { get; set; }

    [JsonPropertyName("instrument_type")]
    public string? InstrumentType { get; set; }

    [JsonPropertyName("instrument_sub_type")]
    public string? InstrumentSubType { get; set; }
}
