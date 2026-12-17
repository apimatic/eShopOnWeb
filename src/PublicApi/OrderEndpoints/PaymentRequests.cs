using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItemRequest>? Items { get; set; }
    public List<CreateOrderItemRequest>? OrderItems { get; set; }
    public List<CreateOrderItemRequest>? CatalogItems { get; set; }
    public List<int>? CatalogItemIds { get; set; }
    public List<int>? Quantities { get; set; }
    public int? CatalogItemId { get; set; }
    public int? ProductId { get; set; }
    public int? Quantity { get; set; }
    public int? Units { get; set; }
    public ShippingAddressRequest? ShipToAddress { get; set; }
    public ShippingAddressRequest? ShippingAddress { get; set; }

    public IReadOnlyList<OrderItemRequestData> ResolveItems()
    {
        var source = Items ?? OrderItems ?? CatalogItems;
        if (source == null && CatalogItemIds != null && CatalogItemIds.Count > 0)
        {
            source = CatalogItemIds.Select((id, index) => new CreateOrderItemRequest
            {
                CatalogItemId = id,
                Quantity = Quantities != null && index < Quantities.Count ? Quantities[index] : 1
            }).ToList();
        }
        if (source == null && (CatalogItemId.HasValue || ProductId.HasValue))
        {
            source = new List<CreateOrderItemRequest>
            {
                new()
                {
                    CatalogItemId = CatalogItemId ?? ProductId,
                    Quantity = Quantity ?? Units
                }
            };
        }

        return source?
            .Select(i => new OrderItemRequestData
            {
                CatalogItemId = i.ResolveCatalogItemId(),
                Quantity = i.ResolveQuantity()
            })
            .ToList() ?? new List<OrderItemRequestData>();
    }

    public Address ResolveShippingAddress()
    {
        var address = ShipToAddress ?? ShippingAddress;
        var street = FirstNonEmpty(address?.Street, address?.AddressLine1, "123 Main St.");
        var city = FirstNonEmpty(address?.City, address?.AdminArea2, "San Jose");
        var state = FirstNonEmpty(address?.State, address?.AdminArea1, "CA");
        var country = FirstNonEmpty(address?.Country, address?.CountryCode, "US");
        var zipCode = FirstNonEmpty(address?.ZipCode, address?.PostalCode, "95131");

        return new Address(street, city, state, country, zipCode);
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
    }
}

public class CreateOrderItemRequest
{
    public int? CatalogItemId { get; set; }
    public int? ProductId { get; set; }
    public int? ItemId { get; set; }
    public int? Id { get; set; }
    public int? Quantity { get; set; }
    public int? Units { get; set; }

    public int ResolveCatalogItemId()
    {
        return CatalogItemId ?? ProductId ?? ItemId ?? Id ?? 0;
    }

    public int ResolveQuantity()
    {
        return Quantity ?? Units ?? 1;
    }
}

public class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }
}

public class CardAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }

    public CardBillingAddress ToCardBillingAddress()
    {
        return new CardBillingAddress
        {
            AddressLine1 = AddressLine1,
            AddressLine2 = AddressLine2,
            City = City ?? AdminArea2,
            State = State ?? AdminArea1,
            PostalCode = PostalCode ?? ZipCode,
            CountryCode = CountryCode ?? Country
        };
    }
}

public class CardInput : BaseRequest
{
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public CardAddressInput? BillingAddress { get; set; }

    public CardDetails ToCardDetails(string? fallbackName = null)
    {
        return new CardDetails
        {
            Name = Name ?? CardholderName ?? fallbackName ?? string.Empty,
            Number = Number ?? CardNumber ?? string.Empty,
            Expiry = Expiry ?? Expiration ?? string.Empty,
            SecurityCode = SecurityCode ?? Cvv ?? Cvc ?? string.Empty,
            BillingAddress = BillingAddress?.ToCardBillingAddress()
        };
    }

    public bool HasAnyCardField()
    {
        return !string.IsNullOrWhiteSpace(Number)
               || !string.IsNullOrWhiteSpace(CardNumber)
               || !string.IsNullOrWhiteSpace(Expiry)
               || !string.IsNullOrWhiteSpace(Expiration)
               || !string.IsNullOrWhiteSpace(SecurityCode)
               || !string.IsNullOrWhiteSpace(Cvv)
               || !string.IsNullOrWhiteSpace(Cvc);
    }
}

public class PayOrderRequest : CardInput
{
    public int OrderId { get; set; }
    public CardInput? Card { get; set; }
    public int? PaymentMethodId { get; set; }
    public int? SavedCardId { get; set; }
    public int? SavedPaymentMethodId { get; set; }

    public int? ResolvePaymentMethodId()
    {
        return PaymentMethodId ?? SavedCardId ?? SavedPaymentMethodId;
    }

    public CardDetails? ResolveCard(string? fallbackName)
    {
        if (Card != null)
        {
            return Card.ToCardDetails(fallbackName);
        }
        if (HasAnyCardField())
        {
            return ToCardDetails(fallbackName);
        }
        return null;
    }
}

public class CreatePaymentMethodRequest : CardInput
{
    public CardInput? Card { get; set; }

    public CardDetails ResolveCard(string? fallbackName)
    {
        if (Card != null)
        {
            return Card.ToCardDetails(fallbackName);
        }
        return ToCardDetails(fallbackName);
    }
}

public class RefundOrderRequest : BaseRequest
{
    public int OrderId { get; set; }
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Reason { get; set; }
    public string? NoteToPayer { get; set; }
}

public class FulfilOrderRequest : BaseRequest
{
    public int OrderId { get; set; }
}

public class CancelOrderRequest : BaseRequest
{
    public int OrderId { get; set; }
}

public class DeletePaymentMethodRequest : BaseRequest
{
    public int PaymentMethodId { get; set; }
}

public class ReconciliationRequest : BaseRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}
