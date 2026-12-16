using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class BillingAddressRequest
{
    public string? AddressLine1 { get; set; }
    [JsonPropertyName("address_line_1")]
    public string? AddressLine1Snake { get => AddressLine1; set => AddressLine1 = value; }
    public string? Line1 { get => AddressLine1; set => AddressLine1 = value; }
    public string? Street { get => AddressLine1; set => AddressLine1 = value; }

    public string? AddressLine2 { get; set; }
    [JsonPropertyName("address_line_2")]
    public string? AddressLine2Snake { get => AddressLine2; set => AddressLine2 = value; }
    public string? Line2 { get => AddressLine2; set => AddressLine2 = value; }

    public string? AdminArea1 { get; set; }
    [JsonPropertyName("admin_area_1")]
    public string? AdminArea1Snake { get => AdminArea1; set => AdminArea1 = value; }
    public string? State { get => AdminArea1; set => AdminArea1 = value; }

    public string? AdminArea2 { get; set; }
    [JsonPropertyName("admin_area_2")]
    public string? AdminArea2Snake { get => AdminArea2; set => AdminArea2 = value; }
    public string? City { get => AdminArea2; set => AdminArea2 = value; }

    public string? AdminArea3 { get; set; }
    [JsonPropertyName("admin_area_3")]
    public string? AdminArea3Snake { get => AdminArea3; set => AdminArea3 = value; }

    public string? PostalCode { get; set; }
    [JsonPropertyName("postal_code")]
    public string? PostalCodeSnake { get => PostalCode; set => PostalCode = value; }
    public string? ZipCode { get => PostalCode; set => PostalCode = value; }
    public string? Zip { get => PostalCode; set => PostalCode = value; }

    public string? CountryCode { get; set; }
    [JsonPropertyName("country_code")]
    public string? CountryCodeSnake { get => CountryCode; set => CountryCode = value; }
    public string? Country { get => CountryCode; set => CountryCode = value; }

    public PayPalAddress ToModel()
    {
        return new PayPalAddress
        {
            AddressLine1 = AddressLine1,
            AddressLine2 = AddressLine2,
            AdminArea1 = AdminArea1,
            AdminArea2 = AdminArea2,
            AdminArea3 = AdminArea3,
            PostalCode = PostalCode,
            CountryCode = CountryCode
        };
    }
}

public class CardRequest
{
    public string? Number { get; set; }
    public string? CardNumber { get => Number; set => Number = value; }
    [JsonPropertyName("card_number")]
    public string? CardNumberSnake { get => Number; set => Number = value; }
    public string? Pan { get => Number; set => Number = value; }

    public string? Expiry { get; set; }
    public string? ExpiryDate { get => Expiry; set => Expiry = value; }
    [JsonPropertyName("expiry_date")]
    public string? ExpiryDateSnake { get => Expiry; set => Expiry = value; }
    public string? Expiration { get => Expiry; set => Expiry = value; }

    public string? SecurityCode { get; set; }
    [JsonPropertyName("security_code")]
    public string? SecurityCodeSnake { get => SecurityCode; set => SecurityCode = value; }
    public string? Cvc { get => SecurityCode; set => SecurityCode = value; }
    public string? Cvv { get => SecurityCode; set => SecurityCode = value; }
    public string? CardCvc { get => SecurityCode; set => SecurityCode = value; }

    public string? Name { get; set; }
    public string? CardholderName { get => Name; set => Name = value; }
    [JsonPropertyName("cardholder_name")]
    public string? CardholderNameSnake { get => Name; set => Name = value; }
    [JsonPropertyName("holder_name")]
    public string? HolderName { get => Name; set => Name = value; }

    public BillingAddressRequest? BillingAddress { get; set; }
    [JsonPropertyName("billing_address")]
    public BillingAddressRequest? BillingAddressSnake { get => BillingAddress; set => BillingAddress = value; }

    public string? Alias { get; set; }

    public PayPalCardDetails ToModel()
    {
        return new PayPalCardDetails
        {
            Number = Number ?? string.Empty,
            Expiry = Expiry ?? string.Empty,
            SecurityCode = SecurityCode ?? string.Empty,
            Name = Name ?? string.Empty,
            BillingAddress = BillingAddress?.ToModel()
        };
    }
}

public class PaymentSourceRequest
{
    public CardRequest? Card { get; set; }
}

public class SavePaymentMethodRequest : CardRequest
{
    public CardRequest? Card { get; set; }
    public PaymentSourceRequest? PaymentSource { get; set; }
    [JsonPropertyName("payment_source")]
    public PaymentSourceRequest? PaymentSourceSnake { get => PaymentSource; set => PaymentSource = value; }

    public CardRequest ResolveCard() => Card ?? PaymentSource?.Card ?? PaymentSourceSnake?.Card ?? this;
}

public class PayOrderRequest : CardRequest
{
    public int OrderId { get; set; }
    public CardRequest? Card { get; set; }
    public PaymentSourceRequest? PaymentSource { get; set; }
    [JsonPropertyName("payment_source")]
    public PaymentSourceRequest? PaymentSourceSnake { get => PaymentSource; set => PaymentSource = value; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? PaymentMethodId { get; set; }

    [JsonPropertyName("payment_method_id")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? PaymentMethodIdSnake { get => PaymentMethodId; set => PaymentMethodId = value; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? SavedCardId { get; set; }

    [JsonPropertyName("saved_card_id")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? SavedCardIdSnake { get => SavedCardId; set => SavedCardId = value; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? SavedPaymentMethodId { get; set; }

    [JsonPropertyName("saved_payment_method_id")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? SavedPaymentMethodIdSnake { get => SavedPaymentMethodId; set => SavedPaymentMethodId = value; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int? PaymentMethod { get; set; }

    public int? ResolvePaymentMethodId()
    {
        return PaymentMethodId ?? SavedCardId ?? SavedPaymentMethodId ?? PaymentMethod;
    }

    public CardRequest? ResolveCard()
    {
        var nested = Card ?? PaymentSource?.Card ?? PaymentSourceSnake?.Card;
        if (nested is not null)
        {
            return nested;
        }

        var hasFlatCard = !string.IsNullOrWhiteSpace(Number) ||
                          !string.IsNullOrWhiteSpace(Expiry) ||
                          !string.IsNullOrWhiteSpace(SecurityCode);
        return hasFlatCard ? this : null;
    }
}

public class CreateOrderItemRequest
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int CatalogItemId { get; set; }

    [JsonPropertyName("catalog_item_id")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int CatalogItemIdSnake { get => CatalogItemId; set => CatalogItemId = value; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int ProductId { get => CatalogItemId; set => CatalogItemId = value; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int ItemId { get => CatalogItemId; set => CatalogItemId = value; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int Id { get => CatalogItemId; set => CatalogItemId = value; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int Quantity { get; set; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int Units { get => Quantity; set => Quantity = value; }

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int Qty { get => Quantity; set => Quantity = value; }
}

public class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
    [JsonPropertyName("zip_code")]
    public string? ZipCodeSnake { get => ZipCode; set => ZipCode = value; }
    public string? Zip { get => ZipCode; set => ZipCode = value; }

    public ShippingAddressModel ToModel()
    {
        return new ShippingAddressModel
        {
            Street = Street,
            City = City,
            State = State,
            Country = Country,
            ZipCode = ZipCode
        };
    }
}

public class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItemRequest>? Items { get; set; }
    public List<CreateOrderItemRequest>? OrderItems { get; set; }
    [JsonPropertyName("order_items")]
    public List<CreateOrderItemRequest>? OrderItemsSnake { get => OrderItems; set => OrderItems = value; }
    public List<CreateOrderItemRequest>? CartItems { get; set; }

    public ShippingAddressRequest? ShippingAddress { get; set; }
    [JsonPropertyName("shipping_address")]
    public ShippingAddressRequest? ShippingAddressSnake { get => ShippingAddress; set => ShippingAddress = value; }
    public ShippingAddressRequest? Address { get => ShippingAddress; set => ShippingAddress = value; }

    public List<CreateOrderItemRequest> ResolveItems()
    {
        return Items ?? OrderItems ?? CartItems ?? new List<CreateOrderItemRequest>();
    }
}

public class RefundOrderRequest : BaseRequest
{
    public int OrderId { get; set; }
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    [JsonPropertyName("idempotency_key")]
    public string? IdempotencyKeySnake { get => IdempotencyKey; set => IdempotencyKey = value; }
    public string? Key { get => IdempotencyKey; set => IdempotencyKey = value; }
    public string? Reason { get; set; }
}
