using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record PlaceOrderItem(int CatalogItemId, int Quantity);
public record PlaceOrderRequest(List<PlaceOrderItem>? Items);
public record PlaceOrderResponse(int OrderId, string Status, decimal Total);

public record CardDto(string? Number, string? Expiry, string? SecurityCode, string? Name)
{
    public CardInput ToInput() => new() { Number = Number, Expiry = Expiry, SecurityCode = SecurityCode, Name = Name };
}

public record PayOrderRequest(CardDto? Card, string? PaymentMethodId);
public record RefundOrderRequest(decimal? Amount, string? IdempotencyKey);
public record SavedCardsResponse(IReadOnlyList<SavedCardView> PaymentMethods, int TotalItems, bool Truncated);
