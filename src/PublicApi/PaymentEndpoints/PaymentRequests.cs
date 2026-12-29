using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PlaceOrderRequest
{
    public List<OrderLine>? Items { get; set; }
    public ShippingAddress? ShipToAddress { get; set; }
}

public class PayOrderRequest
{
    /// <summary>One-off card payment. Never stored.</summary>
    public CardDetails? Card { get; set; }
    /// <summary>Or pay with one of the caller's saved cards.</summary>
    public int? PaymentMethodId { get; set; }
}

public class RefundOrderRequest
{
    /// <summary>Omit for a full refund of what remains.</summary>
    public decimal? Amount { get; set; }
    /// <summary>Caller-supplied idempotency key (the Idempotency-Key header works too).</summary>
    public string? IdempotencyKey { get; set; }
    public string? Reason { get; set; }
}

public class SaveCardRequest
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? IdempotencyKey { get; set; }
}
