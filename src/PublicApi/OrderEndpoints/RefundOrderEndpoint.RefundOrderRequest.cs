namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class RefundOrderRequest : BaseRequest
{
    /// <summary>Amount to return; omit for everything still refundable.</summary>
    public decimal? Amount { get; set; }

    /// <summary>
    /// Caller-chosen key (1-64 of letters, digits, '-', '_'). Repeating a request with the same key returns the same
    /// refund instead of refunding again. May also be sent as the Idempotency-Key header.
    /// </summary>
    public string? IdempotencyKey { get; set; }
}
