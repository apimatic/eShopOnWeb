using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public class ReconciliationRequest : BaseRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}

public class PayPalTransactionDto
{
    [JsonPropertyName("transactionId")]
    public string TransactionId { get; set; } = string.Empty;

    [JsonPropertyName("paypalReferenceId")]
    public string? PayPalReferenceId { get; set; }

    [JsonPropertyName("paypalReferenceIdType")]
    public string? ReferenceIdType { get; set; }

    [JsonPropertyName("transactionEventCode")]
    public string? EventCode { get; set; }

    [JsonPropertyName("transactionInitiationDate")]
    public DateTimeOffset? InitiationDate { get; set; }

    [JsonPropertyName("transactionUpdatedDate")]
    public DateTimeOffset? UpdatedDate { get; set; }

    [JsonPropertyName("transactionStatus")]
    public string? Status { get; set; }

    [JsonPropertyName("transactionAmount")]
    public decimal? Amount { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }

    [JsonPropertyName("feeAmount")]
    public decimal? FeeAmount { get; set; }

    [JsonPropertyName("feeCurrency")]
    public string? FeeCurrency { get; set; }

    [JsonPropertyName("invoiceId")]
    public string? InvoiceId { get; set; }

    [JsonPropertyName("customField")]
    public string? CustomField { get; set; }

    [JsonPropertyName("instrumentType")]
    public string? InstrumentType { get; set; }

    [JsonPropertyName("instrumentSubType")]
    public string? InstrumentSubType { get; set; }

    [JsonPropertyName("subject")]
    public string? Subject { get; set; }

    [JsonPropertyName("note")]
    public string? Note { get; set; }
}

public class ReconciliationMatchDto
{
    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public PayPalTransactionDto PayPalTransaction { get; set; } = new();
}

public class ReconciliationOrderDto
{
    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public decimal RefundedAmount { get; set; }
}

public class ReconciliationResponse : BaseResponse
{
    public ReconciliationResponse(Guid correlationId) : base(correlationId) { }
    public ReconciliationResponse() { }

    [JsonPropertyName("from")]
    public DateTimeOffset From { get; set; }

    [JsonPropertyName("to")]
    public DateTimeOffset To { get; set; }

    [JsonPropertyName("paypalTransactions")]
    public List<PayPalTransactionDto> PayPalTransactions { get; set; } = new();

    [JsonPropertyName("transactions")]
    public List<PayPalTransactionDto> Transactions => PayPalTransactions;

    [JsonPropertyName("matched")]
    public List<ReconciliationMatchDto> Matched { get; set; } = new();

    [JsonPropertyName("unmatchedPaypalTransactions")]
    public List<PayPalTransactionDto> UnmatchedPayPalTransactions { get; set; } = new();

    [JsonPropertyName("unmatchedOrders")]
    public List<ReconciliationOrderDto> UnmatchedOrders { get; set; } = new();
}

public static class ReconciliationDtoMapper
{
    public static PayPalTransactionDto ToDto(PayPalTransaction transaction)
    {
        return new PayPalTransactionDto
        {
            TransactionId = transaction.TransactionId,
            PayPalReferenceId = transaction.PayPalReferenceId,
            ReferenceIdType = transaction.ReferenceIdType,
            EventCode = transaction.EventCode,
            InitiationDate = transaction.InitiationDate,
            UpdatedDate = transaction.UpdatedDate,
            Status = transaction.Status,
            Amount = transaction.Amount,
            Currency = transaction.Currency,
            FeeAmount = transaction.FeeAmount,
            FeeCurrency = transaction.FeeCurrency,
            InvoiceId = transaction.InvoiceId,
            CustomField = transaction.CustomField,
            InstrumentType = transaction.InstrumentType,
            InstrumentSubType = transaction.InstrumentSubType,
            Subject = transaction.Subject,
            Note = transaction.Note
        };
    }
}
