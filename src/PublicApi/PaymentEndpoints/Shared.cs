using System;
using System.Linq;
using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Card entry. ToString is overridden so a card can never reach a log through string formatting.</summary>
public record CardDto(string? Name, string? Number, string? Expiry, string? SecurityCode)
{
    public override string ToString() => "CardDto { redacted }";
    public CardInput ToInput() => new(Name, Number, Expiry, SecurityCode);
}

public static class Caller
{
    /// <summary>The caller's identity is the JWT's name claim (what Order.BuyerId has always held).</summary>
    public static string BuyerId(this ClaimsPrincipal user)
    {
        var id = user.Identity?.Name
                 ?? user.FindFirst(ClaimTypes.Name)?.Value
                 ?? user.FindFirst("unique_name")?.Value
                 ?? user.FindFirst("name")?.Value;
        return string.IsNullOrWhiteSpace(id) ? throw new PaymentException(401, "The token carries no user identity.", "unauthenticated") : id;
    }
}

public static class Shape
{
    /// <summary>Order body with the identifier as a top-level "orderId".</summary>
    public static object Order(OrderView v) => new
    {
        orderId = v.OrderId,
        status = v.Status,
        orderDate = v.OrderDate,
        total = v.Total,
        currency = v.Currency,
        items = v.Items,
        payment = v.Payment
    };

    public static object Refund(RefundView r) => new
    {
        refundId = r.RefundId,
        status = r.Status,
        amount = r.Amount,
        idempotencyKey = r.IdempotencyKey,
        createdAt = r.CreatedAt
    };

    public static object Card(SavedCardView c) => new
    {
        paymentMethodId = c.PaymentMethodId,
        description = c.Description,
        brand = c.Brand,
        lastDigits = c.LastDigits,
        expiry = c.Expiry,
        nameOnCard = c.NameOnCard,
        createdAt = c.CreatedAt
    };
}
