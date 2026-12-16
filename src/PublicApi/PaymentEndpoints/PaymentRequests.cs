using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class BillingAddressRequest
{
    public string? AddressLine1 { get; set; }
    public string? Line1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? Line2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? State { get; set; }
    public string? AdminArea2 { get; set; }
    public string? City { get; set; }
    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }

    public PaymentAddressInput ToInput()
    {
        return new PaymentAddressInput
        {
            AddressLine1 = FirstNonEmpty(AddressLine1, Line1),
            AddressLine2 = FirstNonEmpty(AddressLine2, Line2),
            AdminArea1 = FirstNonEmpty(AdminArea1, State),
            AdminArea2 = FirstNonEmpty(AdminArea2, City),
            PostalCode = FirstNonEmpty(PostalCode, ZipCode),
            CountryCode = FirstNonEmpty(CountryCode, Country)
        };
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}

public class CardDetailsRequest : BaseRequest
{
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? Expiration { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }

    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }

    public PaymentCardInput ToInput()
    {
        PaymentAddressInput? address = BillingAddress?.ToInput();
        if (address is null && (!string.IsNullOrWhiteSpace(AddressLine1) || !string.IsNullOrWhiteSpace(AdminArea2) ||
            !string.IsNullOrWhiteSpace(PostalCode) || !string.IsNullOrWhiteSpace(CountryCode)))
        {
            address = new PaymentAddressInput
            {
                AddressLine1 = AddressLine1,
                AddressLine2 = AddressLine2,
                AdminArea1 = AdminArea1,
                AdminArea2 = AdminArea2,
                PostalCode = PostalCode,
                CountryCode = CountryCode
            };
        }

        return new PaymentCardInput
        {
            Name = FirstNonEmpty(Name, CardholderName),
            Number = FirstNonEmpty(Number, CardNumber),
            Expiry = FirstNonEmpty(Expiry, ExpiryDate, Expiration),
            SecurityCode = FirstNonEmpty(SecurityCode, Cvv, Cvc),
            BillingAddress = address
        };
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}

public class SavePaymentMethodRequest : CardDetailsRequest
{
    [JsonIgnore]
    public string? BuyerId { get; set; }

    public CardDetailsRequest? Card { get; set; }

    public CardDetailsRequest ResolveCardSource() => Card ?? this;
}

public class PayOrderRequest : CardDetailsRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }

    [JsonIgnore]
    public string? BuyerId { get; set; }

    public CardDetailsRequest? Card { get; set; }
    public int? PaymentMethodId { get; set; }
    public int? SavedCardId { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public int? PaymentMethodIdAlias { get; set; }

    public int? ResolvePaymentMethodId()
        => PaymentMethodId ?? SavedCardId ?? SavedPaymentMethodId ?? PaymentMethodIdAlias;

    public CardDetailsRequest ResolveCardSource() => Card ?? this;
}

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int? ProductId { get; set; }
    public int? Id { get; set; }
    public int Quantity { get; set; }
    public int? Units { get; set; }
    public int? Qty { get; set; }

    public int ResolveCatalogItemId() => CatalogItemId != 0 ? CatalogItemId : (ProductId ?? Id ?? 0);
    public int ResolveQuantity() => Quantity != 0 ? Quantity : (Units ?? Qty ?? 0);
}

public class ShipToAddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? Line1 { get; set; }
    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }

    public Address ToAddress()
    {
        return new Address(
            FirstNonEmpty(Street, AddressLine1, Line1) ?? "Unknown",
            FirstNonEmpty(City, AdminArea2) ?? "Unknown",
            FirstNonEmpty(State, AdminArea1) ?? string.Empty,
            FirstNonEmpty(Country, CountryCode) ?? "US",
            FirstNonEmpty(ZipCode, PostalCode) ?? "00000");
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}

public class CreateOrderRequest : BaseRequest
{
    [JsonIgnore]
    public string? BuyerId { get; set; }

    public List<OrderItemRequest>? Items { get; set; }
    public List<OrderItemRequest>? OrderItems { get; set; }
    public int? CatalogItemId { get; set; }
    public int? ProductId { get; set; }
    public int? Quantity { get; set; }
    public ShipToAddressRequest? ShipToAddress { get; set; }
    public ShipToAddressRequest? ShippingAddress { get; set; }

    public List<(int CatalogItemId, int Quantity)> ResolveItems()
    {
        var source = Items ?? OrderItems;
        if (source is not null && source.Count > 0)
        {
            return source
                .Select(i => (i.ResolveCatalogItemId(), i.ResolveQuantity()))
                .ToList();
        }

        var singleId = CatalogItemId ?? ProductId;
        if (singleId.HasValue && singleId.Value > 0)
        {
            return new List<(int CatalogItemId, int Quantity)> { (singleId.Value, Quantity ?? 0) };
        }

        return new List<(int CatalogItemId, int Quantity)>();
    }

    public Address ResolveAddress()
    {
        var source = ShipToAddress ?? ShippingAddress;
        return source?.ToAddress() ?? new Address("Unknown", "Unknown", string.Empty, "US", "00000");
    }
}

public class FulfilOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
}

public class CancelOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }

    [JsonIgnore]
    public string? BuyerId { get; set; }

    [JsonIgnore]
    public bool IsAdministrator { get; set; }

    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Key { get; set; }
    public string? NoteToPayer { get; set; }
    public string? Reason { get; set; }

    public string? ResolveIdempotencyKey() => FirstNonEmpty(IdempotencyKey, Key);
    public string? ResolveNote() => FirstNonEmpty(NoteToPayer, Reason);

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}

public class MyOrdersRequest : BaseRequest
{
    [JsonIgnore]
    public string? BuyerId { get; set; }
}

public class ReconciliationRequest : BaseRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}

public class ListPaymentMethodsRequest : BaseRequest
{
    [JsonIgnore]
    public string? BuyerId { get; set; }
}

public class DeletePaymentMethodRequest : BaseRequest
{
    [JsonIgnore]
    public int PaymentMethodId { get; set; }

    [JsonIgnore]
    public string? BuyerId { get; set; }
}
