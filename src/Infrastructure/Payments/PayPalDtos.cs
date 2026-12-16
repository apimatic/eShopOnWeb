using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

internal sealed class LinkDto
{
    [JsonPropertyName("href")] public string? Href { get; set; }
    [JsonPropertyName("rel")] public string? Rel { get; set; }
    [JsonPropertyName("method")] public string? Method { get; set; }
}

internal sealed class MoneyDto
{
    [JsonPropertyName("currency_code")] public string? CurrencyCode { get; set; }
    [JsonPropertyName("value")] public string? Value { get; set; }
}

internal sealed class StatusDetailsDto
{
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

internal sealed class CardSourceDto
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("last_digits")] public string? LastDigits { get; set; }
    [JsonPropertyName("brand")] public string? Brand { get; set; }
    [JsonPropertyName("expiry")] public string? Expiry { get; set; }
}

internal sealed class PaymentSourceDto
{
    [JsonPropertyName("card")] public CardSourceDto? Card { get; set; }
}

internal sealed class AuthorizationDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("amount")] public MoneyDto? Amount { get; set; }
    [JsonPropertyName("expiration_time")] public string? ExpirationTime { get; set; }
    [JsonPropertyName("create_time")] public string? CreateTime { get; set; }
    [JsonPropertyName("update_time")] public string? UpdateTime { get; set; }
    [JsonPropertyName("status_details")] public StatusDetailsDto? StatusDetails { get; set; }
}

internal sealed class PaymentsDto
{
    [JsonPropertyName("authorizations")] public List<AuthorizationDto>? Authorizations { get; set; }
}

internal sealed class PurchaseUnitDto
{
    [JsonPropertyName("payments")] public PaymentsDto? Payments { get; set; }
}

internal sealed class OrderResponseDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("intent")] public string? Intent { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("links")] public List<LinkDto>? Links { get; set; }
    [JsonPropertyName("purchase_units")] public List<PurchaseUnitDto>? PurchaseUnits { get; set; }
    [JsonPropertyName("payment_source")] public PaymentSourceDto? PaymentSource { get; set; }
}

internal sealed class SellerReceivableBreakdownDto
{
    [JsonPropertyName("gross_amount")] public MoneyDto? GrossAmount { get; set; }
    [JsonPropertyName("paypal_fee")] public MoneyDto? PayPalFee { get; set; }
    [JsonPropertyName("net_amount")] public MoneyDto? NetAmount { get; set; }
}

internal sealed class CaptureResponseDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("amount")] public MoneyDto? Amount { get; set; }
    [JsonPropertyName("final_capture")] public bool? FinalCapture { get; set; }
    [JsonPropertyName("seller_receivable_breakdown")] public SellerReceivableBreakdownDto? SellerReceivableBreakdown { get; set; }
    [JsonPropertyName("create_time")] public string? CreateTime { get; set; }
    [JsonPropertyName("update_time")] public string? UpdateTime { get; set; }
    [JsonPropertyName("status_details")] public StatusDetailsDto? StatusDetails { get; set; }
}

internal sealed class SellerPayableBreakdownDto
{
    [JsonPropertyName("gross_amount")] public MoneyDto? GrossAmount { get; set; }
    [JsonPropertyName("paypal_fee")] public MoneyDto? PayPalFee { get; set; }
    [JsonPropertyName("net_amount")] public MoneyDto? NetAmount { get; set; }
    [JsonPropertyName("total_refunded_amount")] public MoneyDto? TotalRefundedAmount { get; set; }
}

internal sealed class RefundResponseDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("amount")] public MoneyDto? Amount { get; set; }
    [JsonPropertyName("note_to_payer")] public string? NoteToPayer { get; set; }
    [JsonPropertyName("seller_payable_breakdown")] public SellerPayableBreakdownDto? SellerPayableBreakdown { get; set; }
    [JsonPropertyName("create_time")] public string? CreateTime { get; set; }
    [JsonPropertyName("update_time")] public string? UpdateTime { get; set; }
}

internal sealed class CustomerDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
}

internal sealed class SetupTokenResponseDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("customer")] public CustomerDto? Customer { get; set; }
    [JsonPropertyName("payment_source")] public PaymentSourceDto? PaymentSource { get; set; }
    [JsonPropertyName("links")] public List<LinkDto>? Links { get; set; }
}

internal sealed class PaymentTokenResponseDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("customer")] public CustomerDto? Customer { get; set; }
    [JsonPropertyName("payment_source")] public PaymentSourceDto? PaymentSource { get; set; }
    [JsonPropertyName("create_time")] public string? CreateTime { get; set; }
}

internal sealed class TransactionInfoDto
{
    [JsonPropertyName("transaction_id")] public string? TransactionId { get; set; }
    [JsonPropertyName("paypal_reference_id")] public string? PayPalReferenceId { get; set; }
    [JsonPropertyName("paypal_reference_id_type")] public string? PayPalReferenceIdType { get; set; }
    [JsonPropertyName("transaction_event_code")] public string? TransactionEventCode { get; set; }
    [JsonPropertyName("transaction_initiation_date")] public string? TransactionInitiationDate { get; set; }
    [JsonPropertyName("transaction_updated_date")] public string? TransactionUpdatedDate { get; set; }
    [JsonPropertyName("transaction_amount")] public MoneyDto? TransactionAmount { get; set; }
    [JsonPropertyName("fee_amount")] public MoneyDto? FeeAmount { get; set; }
    [JsonPropertyName("transaction_status")] public string? TransactionStatus { get; set; }
    [JsonPropertyName("invoice_id")] public string? InvoiceId { get; set; }
    [JsonPropertyName("custom_field")] public string? CustomField { get; set; }
    [JsonPropertyName("transaction_subject")] public string? TransactionSubject { get; set; }
    [JsonPropertyName("transaction_note")] public string? TransactionNote { get; set; }
    [JsonPropertyName("instrument_type")] public string? InstrumentType { get; set; }
    [JsonPropertyName("instrument_sub_type")] public string? InstrumentSubType { get; set; }
}

internal sealed class TransactionDetailDto
{
    [JsonPropertyName("transaction_info")] public TransactionInfoDto? TransactionInfo { get; set; }
}

internal sealed class TransactionSearchResponseDto
{
    [JsonPropertyName("transaction_details")] public List<TransactionDetailDto>? TransactionDetails { get; set; }
    [JsonPropertyName("total_items")] public int? TotalItems { get; set; }
    [JsonPropertyName("total_pages")] public int? TotalPages { get; set; }
    [JsonPropertyName("page")] public int? Page { get; set; }
}

internal sealed class ErrorResponseDto
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("debug_id")] public string? DebugId { get; set; }
    [JsonPropertyName("details")] public List<ErrorDetailDto>? Details { get; set; }
}

internal sealed class ErrorDetailDto
{
    [JsonPropertyName("issue")] public string? Issue { get; set; }
    [JsonPropertyName("field")] public string? Field { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
}

internal sealed class TokenResponseDto
{
    [JsonPropertyName("access_token")] public string? AccessToken { get; set; }
    [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
}
