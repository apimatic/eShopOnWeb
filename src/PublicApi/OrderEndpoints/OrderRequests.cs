using System.Collections.Generic;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

// ---- bodies (JSON) ----

public class CreateOrderBody
{
    public List<CreateOrderItemBody>? Items { get; set; }
    public ShipToAddressDto? ShipToAddress { get; set; }
}

public class CreateOrderItemBody
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

/// <summary>Either <see cref="Card"/> (one-off) or <see cref="PaymentMethodId"/> (a saved card) — exactly one.</summary>
public class PayOrderBody
{
    public CardBody? Card { get; set; }
    public int? PaymentMethodId { get; set; }
}

/// <summary>Raw card details. Forwarded to PayPal only; never stored or logged.</summary>
public class CardBody
{
    public string? Number { get; set; }

    /// <summary>YYYY-MM.</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }
    public BillingAddressBody? BillingAddress { get; set; }

    public override string ToString() => "CardBody { [redacted] }";

    public CardDetails ToCardDetails() =>
        new(Number?.Replace(" ", string.Empty).Replace("-", string.Empty) ?? string.Empty,
            Expiry?.Trim() ?? string.Empty,
            string.IsNullOrWhiteSpace(SecurityCode) ? null : SecurityCode.Trim(),
            string.IsNullOrWhiteSpace(Name) ? null : Name.Trim(),
            BillingAddress is null
                ? null
                : new CardBillingAddress(
                    BillingAddress.AddressLine1,
                    BillingAddress.AddressLine2,
                    BillingAddress.City,
                    BillingAddress.State,
                    BillingAddress.PostalCode,
                    BillingAddress.CountryCode?.Trim().ToUpperInvariant() ?? string.Empty));
}

public class BillingAddressBody
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }

    /// <summary>Two-letter ISO country code, e.g. US.</summary>
    public string? CountryCode { get; set; }
}

public class RefundOrderBody
{
    /// <summary>Amount to refund; omit to refund everything still refundable.</summary>
    public decimal? Amount { get; set; }

    /// <summary>Caller-chosen key; repeating a refund under the same key never refunds twice. May instead be sent as the Idempotency-Key header.</summary>
    public string? IdempotencyKey { get; set; }
}

// ---- endpoint requests ----

public class CreateOrderRequest : BaseRequest
{
    public CreateOrderRequest(string buyerId, CreateOrderBody body, CancellationToken cancellationToken)
    {
        BuyerId = buyerId;
        Body = body;
        CancellationToken = cancellationToken;
    }

    public string BuyerId { get; }
    public CreateOrderBody Body { get; }
    public CancellationToken CancellationToken { get; }
}

public class PayOrderRequest : BaseRequest
{
    public PayOrderRequest(string buyerId, int orderId, PayOrderBody body, CancellationToken cancellationToken)
    {
        BuyerId = buyerId;
        OrderId = orderId;
        Body = body;
        CancellationToken = cancellationToken;
    }

    public string BuyerId { get; }
    public int OrderId { get; }
    public PayOrderBody Body { get; }
    public CancellationToken CancellationToken { get; }
}

public class OrderActionRequest : BaseRequest
{
    public OrderActionRequest(int orderId, CancellationToken cancellationToken)
    {
        OrderId = orderId;
        CancellationToken = cancellationToken;
    }

    public int OrderId { get; }
    public CancellationToken CancellationToken { get; }
}

public class RefundOrderRequest : BaseRequest
{
    public RefundOrderRequest(string buyerId, int orderId, decimal? amount, string idempotencyKey, CancellationToken cancellationToken)
    {
        BuyerId = buyerId;
        OrderId = orderId;
        Amount = amount;
        IdempotencyKey = idempotencyKey;
        CancellationToken = cancellationToken;
    }

    public string BuyerId { get; }
    public int OrderId { get; }
    public decimal? Amount { get; }
    public string IdempotencyKey { get; }
    public CancellationToken CancellationToken { get; }
}

public class ListMyOrdersRequest : BaseRequest
{
    public ListMyOrdersRequest(string buyerId, CancellationToken cancellationToken)
    {
        BuyerId = buyerId;
        CancellationToken = cancellationToken;
    }

    public string BuyerId { get; }
    public CancellationToken CancellationToken { get; }
}
