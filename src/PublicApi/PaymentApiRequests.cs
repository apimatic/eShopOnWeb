using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi;

public class CreateOrderItemRequest
{
    [JsonConverter(typeof(FlexibleInt32Converter))]
    public int CatalogItemId { get; set; }

    [JsonConverter(typeof(FlexibleInt32Converter))]
    public int catalog_item_id { get; set; }

    [JsonConverter(typeof(FlexibleInt32Converter))]
    public int ProductId { get; set; }

    [JsonConverter(typeof(FlexibleInt32Converter))]
    public int Id { get; set; }

    [JsonConverter(typeof(FlexibleInt32Converter))]
    public int Quantity { get; set; }

    [JsonConverter(typeof(FlexibleInt32Converter))]
    public int Units { get; set; }

    [JsonConverter(typeof(FlexibleInt32Converter))]
    public int Qty { get; set; }

    public int ResolveCatalogItemId() => CatalogItemId != 0 ? CatalogItemId : (catalog_item_id != 0 ? catalog_item_id : (ProductId != 0 ? ProductId : Id));
    public int ResolveQuantity() => Quantity != 0 ? Quantity : (Units != 0 ? Units : Qty);
}

public class CreateOrderRequest
{
    public List<CreateOrderItemRequest>? Items { get; set; }
    public List<CreateOrderItemRequest>? Cart { get; set; }
    public PaymentAddress? ShippingAddress { get; set; }
    public PaymentAddress? shipping_address { get => ShippingAddress; set => ShippingAddress = value; }
    public PaymentAddress? Address { get; set; }

    [JsonConverter(typeof(FlexibleNullableInt32Converter))]
    public int? CatalogItemId { get; set; }

    [JsonConverter(typeof(FlexibleNullableInt32Converter))]
    public int? catalog_item_id { get => CatalogItemId; set => CatalogItemId = value; }

    [JsonConverter(typeof(FlexibleNullableInt32Converter))]
    public int? Quantity { get; set; }
}

public class PayOrderRequest
{
    public int OrderId { get; set; }
    public PaymentCardDetails? Card { get; set; }

    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? card_number { get => CardNumber; set => CardNumber = value; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? SecurityCode { get; set; }
    public string? security_code { get => SecurityCode; set => SecurityCode = value; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? cardholder_name { get => CardholderName; set => CardholderName = value; }
    public PaymentAddress? BillingAddress { get; set; }
    public PaymentAddress? billing_address { get => BillingAddress; set => BillingAddress = value; }

    [JsonConverter(typeof(FlexibleNullableInt32Converter))]
    public int? PaymentMethodId { get; set; }

    [JsonConverter(typeof(FlexibleNullableInt32Converter))]
    public int? payment_method_id { get => PaymentMethodId; set => PaymentMethodId = value; }

    [JsonConverter(typeof(FlexibleNullableInt32Converter))]
    public int? SavedPaymentMethodId { get; set; }

    [JsonConverter(typeof(FlexibleNullableInt32Converter))]
    public int? saved_payment_method_id { get => SavedPaymentMethodId; set => SavedPaymentMethodId = value; }

    [JsonConverter(typeof(FlexibleNullableInt32Converter))]
    public int? SavedCardId { get; set; }

    [JsonConverter(typeof(FlexibleNullableInt32Converter))]
    public int? saved_card_id { get => SavedCardId; set => SavedCardId = value; }

    public PaymentCardDetails? ResolveCard()
    {
        if (Card != null)
        {
            if (Card.BillingAddress == null && BillingAddress != null)
            {
                Card.BillingAddress = BillingAddress;
            }
            return Card;
        }

        if (!string.IsNullOrWhiteSpace(Number) || !string.IsNullOrWhiteSpace(CardNumber) ||
            !string.IsNullOrWhiteSpace(Expiry) || !string.IsNullOrWhiteSpace(Expiration) ||
            !string.IsNullOrWhiteSpace(SecurityCode) || !string.IsNullOrWhiteSpace(Cvv) ||
            !string.IsNullOrWhiteSpace(Cvc))
        {
            return new PaymentCardDetails
            {
                Number = Number,
                CardNumber = CardNumber,
                Expiry = Expiry,
                Expiration = Expiration,
                SecurityCode = SecurityCode,
                Cvv = Cvv,
                Cvc = Cvc,
                Name = Name,
                CardholderName = CardholderName,
                BillingAddress = BillingAddress
            };
        }
        return null;
    }

    public int? ResolvePaymentMethodId() => PaymentMethodId ?? SavedPaymentMethodId ?? SavedCardId;
}

public class FulfilOrderRequest
{
    public FulfilOrderRequest(int orderId) { OrderId = orderId; }
    public int OrderId { get; }
}

public class CancelOrderRequest
{
    public CancelOrderRequest(int orderId) { OrderId = orderId; }
    public int OrderId { get; }
}

public class RefundOrderRequest
{
    public int OrderId { get; set; }

    [JsonConverter(typeof(FlexibleNullableDecimalConverter))]
    public decimal? Amount { get; set; }

    public string? IdempotencyKey { get; set; }
    public string? idempotency_key { get => IdempotencyKey; set => IdempotencyKey = value; }
    public string? Reason { get; set; }
    public string? Note { get; set; }
    public string? NoteToPayer { get; set; }
}

public class CreatePaymentMethodRequest
{
    public PaymentCardDetails? Card { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? card_number { get => CardNumber; set => CardNumber = value; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? SecurityCode { get; set; }
    public string? security_code { get => SecurityCode; set => SecurityCode = value; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? cardholder_name { get => CardholderName; set => CardholderName = value; }
    public PaymentAddress? BillingAddress { get; set; }
    public PaymentAddress? billing_address { get => BillingAddress; set => BillingAddress = value; }

    public PaymentCardDetails ResolveCard()
    {
        if (Card != null)
        {
            if (Card.BillingAddress == null && BillingAddress != null)
            {
                Card.BillingAddress = BillingAddress;
            }
            return Card;
        }

        return new PaymentCardDetails
        {
            Number = Number,
            CardNumber = CardNumber,
            Expiry = Expiry,
            Expiration = Expiration,
            SecurityCode = SecurityCode,
            Cvv = Cvv,
            Cvc = Cvc,
            Name = Name,
            CardholderName = CardholderName,
            BillingAddress = BillingAddress
        };
    }
}

public class DeletePaymentMethodRequest
{
    public DeletePaymentMethodRequest(int paymentMethodId) { PaymentMethodId = paymentMethodId; }
    public int PaymentMethodId { get; }
}

public class ReconciliationRequest
{
    public ReconciliationRequest(string? from, string? to)
    {
        From = from;
        To = to;
    }
    public string? From { get; }
    public string? To { get; }
}
