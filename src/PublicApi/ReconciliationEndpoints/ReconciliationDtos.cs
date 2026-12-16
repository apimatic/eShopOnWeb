using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public class PayPalTransactionDto
{
    public string? TransactionId { get; set; }
    public string? ReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal? FeeAmount { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
    public int? MatchedOrderId { get; set; }
    public string MatchStatus { get; set; } = "Unmatched";
}

public class ReconciliationOrderDto
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
}

public class ReconciliationSummaryDto
{
    public int PayPalTransactionCount { get; set; }
    public int MatchedTransactionCount { get; set; }
    public int UnmatchedTransactionCount { get; set; }
    public int MatchedOrderCount { get; set; }
    public int UnmatchedOrderCount { get; set; }
}

public class ReconciliationResponse : BaseResponse
{
    public ReconciliationResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ReconciliationResponse()
    {
    }

    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<PayPalTransactionDto> PayPalTransactions { get; set; } = new();
    public List<PayPalTransactionDto> UnmatchedPayPalTransactions { get; set; } = new();
    public List<ReconciliationOrderDto> MatchedOrders { get; set; } = new();
    public List<ReconciliationOrderDto> UnmatchedOrders { get; set; } = new();
    public ReconciliationSummaryDto Summary { get; set; } = new();
}
