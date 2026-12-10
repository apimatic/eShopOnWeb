using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class ReconciliationRequest
{
    public DateTimeOffset? From { get; set; }
    public DateTimeOffset? To { get; set; }
}

public class ReconciliationResponse : BaseResponse
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public string Currency { get; set; } = string.Empty;
    public int PagesRead { get; set; }
    public int TotalPages { get; set; }
    public bool Truncated { get; set; }
    public List<ReconciliationItemResponse> Items { get; set; } = new();
}

public class ReconciliationItemResponse
{
    public string? PayPalTransactionId { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public decimal Fee { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? InitiatedAt { get; set; }
    public int? MatchedOrderId { get; set; }
    public string MatchStatus { get; set; } = string.Empty;
}
