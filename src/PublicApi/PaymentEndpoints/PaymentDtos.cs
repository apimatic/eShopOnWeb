using System.Collections.Generic;
using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Card entry. ToString is redacted so it can never leak through a log or an exception message.</summary>
public class CardDetailsDto
{
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Name { get; set; }

    // Common aliases so callers may use either spelling.
    public string? CardNumber { get => Number; set => Number ??= value; }
    public string? Cvv { get => SecurityCode; set => SecurityCode ??= value; }
    public string? Cvc { get => SecurityCode; set => SecurityCode ??= value; }
    public string? CardholderName { get => Name; set => Name ??= value; }

    public bool IsEmpty => string.IsNullOrWhiteSpace(Number) && string.IsNullOrWhiteSpace(Expiry) && string.IsNullOrWhiteSpace(SecurityCode);
    public CardInput ToInput() => new() { Number = Number, Expiry = Expiry, SecurityCode = SecurityCode, Name = Name };
    public override string ToString() => "[card details redacted]";
}

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class ShipToAddressDto
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }

    public Address ToAddress() => new(Street ?? "n/a", City ?? "n/a", State ?? "n/a", Country ?? "n/a", ZipCode ?? "n/a");
}

public class PlaceOrderRequest : BaseRequest
{
    public List<OrderItemDto>? Items { get; set; }
    public ShipToAddressDto? ShipToAddress { get; set; }
}

public class PayOrderRequest : CardDetailsDto
{
    /// <summary>One-off card payment (nested). Card fields may also be given at the top level. Mutually exclusive with <see cref="PaymentMethodId"/>.</summary>
    public CardDetailsDto? Card { get; set; }
    public CardInput? ResolveCard() => Card is { IsEmpty: false } c ? c.ToInput() : (IsEmpty ? null : ToInput());
    public override string ToString() => "[card details redacted]";
    /// <summary>A saved card of the signed-in shopper.</summary>
    public string? PaymentMethodId { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    /// <summary>Caller-supplied; repeating a request under the same key never refunds twice.</summary>
    public string? IdempotencyKey { get; set; }
    /// <summary>Omit to refund whatever is still refundable.</summary>
    public decimal? Amount { get; set; }
}

public class SaveCardRequest : CardDetailsDto
{
    public CardDetailsDto? Card { get; set; }
    public CardInput? ResolveCard() => Card is { IsEmpty: false } c ? c.ToInput() : (IsEmpty ? null : ToInput());
    public override string ToString() => "[card details redacted]";
}

public static class UserExtensions
{
    /// <summary>The JWT carries the user name; it is also what <c>Order.BuyerId</c> holds.</summary>
    public static string? OwnerId(this ClaimsPrincipal user) => user.Identity?.Name;
}
