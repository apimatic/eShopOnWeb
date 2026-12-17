using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class AddressInputDto
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class CardInputDto
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public AddressInputDto? BillingAddress { get; set; }
}

public class CreateOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class CreateOrderRequest
{
    public List<CreateOrderItemRequest> Items { get; set; } = new();
    public AddressInputDto? ShippingAddress { get; set; }
}

public class PayOrderRequest : CardInputDto
{
    [JsonIgnore]
    public int OrderId { get; set; }

    public JsonElement? PaymentMethodId { get; set; }
    public JsonElement? SavedPaymentMethodId { get; set; }
    public CardInputDto? Card { get; set; }
}

public class FulfilOrderRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
}

public class CancelOrderRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
}

public class RefundOrderRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }

    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? NoteToPayer { get; set; }
}

public class CreatePaymentMethodRequest : CardInputDto
{
    public CardInputDto? Card { get; set; }
}

public class ListPaymentMethodsRequest
{
}

public class DeletePaymentMethodRequest
{
    [JsonIgnore]
    public int PaymentMethodId { get; set; }
}

public class ListOrdersRequest
{
}

public class ReconciliationRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}

public class OrderItemResponse
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public string PictureUri { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
    public decimal LineTotal { get; set; }
}

public class RefundInfoResponse
{
    public int RefundId { get; set; }
    public string ProviderRefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentInfoResponse
{
    public int PaymentId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string? ProviderOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public DateTimeOffset? AuthorizedAt { get; set; }
    public decimal AuthorizedAmount { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal CapturedAmount { get; set; }
    public decimal PayPalFee { get; set; }
    public decimal NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public List<RefundInfoResponse> Refunds { get; set; } = new();
}

public class OrderResponse
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public AddressResponse? ShipToAddress { get; set; }
    public List<OrderItemResponse> Items { get; set; } = new();
    public PaymentInfoResponse? Payment { get; set; }
}

public class AddressResponse
{
    public string Street { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
    public string ZipCode { get; set; } = string.Empty;
}

public class PaymentMethodResponse
{
    public int PaymentMethodId { get; set; }
    public string CardBrand { get; set; } = string.Empty;
    public string LastDigits { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string CardholderName { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public class ListPaymentMethodsResponse
{
    public List<PaymentMethodResponse> PaymentMethods { get; set; } = new();
}

public class ListOrdersResponse
{
    public List<OrderResponse> Orders { get; set; } = new();
}

public class RefundResponse
{
    public int RefundId { get; set; }
    public string ProviderRefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal TotalRefunded { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public PaymentInfoResponse? Payment { get; set; }
}

public static class PaymentApiMapping
{
    public static OrderResponse ToOrderResponse(Order order, string? configuredCurrency)
    {
        var payment = order.Payment;
        return new OrderResponse
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            Status = order.Status.ToString(),
            PaymentStatus = payment?.Status.ToString()
                ?? (order.Status == OrderStatus.Cancelled ? PaymentStatus.Cancelled.ToString() : PaymentStatus.AwaitingPayment.ToString()),
            OrderDate = order.OrderDate,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            Total = order.Total(),
            Currency = !string.IsNullOrWhiteSpace(payment?.Currency)
                ? payment!.Currency
                : configuredCurrency ?? string.Empty,
            ShipToAddress = new AddressResponse
            {
                Street = order.ShipToAddress?.Street ?? string.Empty,
                City = order.ShipToAddress?.City ?? string.Empty,
                State = order.ShipToAddress?.State ?? string.Empty,
                Country = order.ShipToAddress?.Country ?? string.Empty,
                ZipCode = order.ShipToAddress?.ZipCode ?? string.Empty
            },
            Items = order.OrderItems.Select(i => new OrderItemResponse
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                PictureUri = i.ItemOrdered.PictureUri,
                UnitPrice = i.UnitPrice,
                Units = i.Units,
                LineTotal = i.UnitPrice * i.Units
            }).ToList(),
            Payment = payment is null ? null : ToPaymentInfo(payment)
        };
    }

    public static PaymentInfoResponse ToPaymentInfo(Payment payment)
    {
        return new PaymentInfoResponse
        {
            PaymentId = payment.Id,
            Status = payment.Status.ToString(),
            Currency = payment.Currency,
            ProviderOrderId = payment.ProviderOrderId,
            AuthorizationId = payment.AuthorizationId,
            AuthorizationStatus = payment.AuthorizationStatus,
            AuthorizationExpiresAt = payment.AuthorizationExpiresAt,
            AuthorizedAt = payment.AuthorizedAt,
            AuthorizedAmount = payment.AuthorizedAmount,
            CaptureId = payment.CaptureId,
            CaptureStatus = payment.CaptureStatus,
            CapturedAmount = payment.CapturedAmount,
            PayPalFee = payment.PayPalFee,
            NetAmount = payment.NetAmount,
            RefundedAmount = payment.RefundedAmount,
            RemainingRefundableAmount = Math.Max(0m, payment.CapturedAmount - payment.RefundedAmount),
            Refunds = payment.Refunds.Select(r => new RefundInfoResponse
            {
                RefundId = r.Id,
                ProviderRefundId = r.ProviderRefundId,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                IdempotencyKey = r.IdempotencyKey,
                CreatedAt = r.CreatedAt
            }).ToList()
        };
    }

    public static PaymentMethodResponse ToPaymentMethodResponse(PaymentMethod method)
    {
        return new PaymentMethodResponse
        {
            PaymentMethodId = method.Id,
            CardBrand = method.CardBrand,
            LastDigits = method.LastDigits,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            CreatedAt = method.CreatedAt
        };
    }

    public static RefundResponse ToRefundResponse(Order order, PaymentRefund refund)
    {
        var payment = order.Payment;
        return new RefundResponse
        {
            RefundId = refund.Id,
            ProviderRefundId = refund.ProviderRefundId,
            OrderId = order.Id,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            TotalRefunded = payment?.RefundedAmount ?? refund.Amount,
            RemainingRefundableAmount = payment is null
                ? 0m
                : Math.Max(0m, payment.CapturedAmount - payment.RefundedAmount),
            Payment = payment is null ? null : ToPaymentInfo(payment)
        };
    }

    public static CardPaymentInput? ToCardPaymentInput(CardInputDto flat, CardInputDto? nested)
    {
        var source = nested ?? flat;
        if (source is null)
        {
            return null;
        }

        var hasAnyValue =
            !string.IsNullOrWhiteSpace(source.Name) ||
            !string.IsNullOrWhiteSpace(source.Number) ||
            !string.IsNullOrWhiteSpace(source.CardNumber) ||
            !string.IsNullOrWhiteSpace(source.Expiry) ||
            !string.IsNullOrWhiteSpace(source.Expiration) ||
            !string.IsNullOrWhiteSpace(source.SecurityCode) ||
            !string.IsNullOrWhiteSpace(source.Cvv) ||
            !string.IsNullOrWhiteSpace(source.Cvc) ||
            source.BillingAddress is not null;

        if (!hasAnyValue)
        {
            return null;
        }

        return new CardPaymentInput
        {
            Name = source.Name,
            Number = source.Number ?? source.CardNumber,
            Expiry = source.Expiry ?? source.Expiration,
            SecurityCode = source.SecurityCode ?? source.Cvv ?? source.Cvc,
            BillingAddress = source.BillingAddress is null
                ? null
                : new CardBillingAddress
                {
                    AddressLine1 = source.BillingAddress.Street,
                    City = source.BillingAddress.City,
                    State = source.BillingAddress.State,
                    PostalCode = source.BillingAddress.ZipCode,
                    CountryCode = source.BillingAddress.Country
                }
        };
    }

    public static int? ParseOptionalInt(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        var value = element.Value;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed))
        {
            return parsed;
        }

        throw new PaymentOperationException(400, "INVALID_PAYMENT_METHOD_ID", "paymentMethodId must be an integer.");
    }

    public static Address ToAddress(AddressInputDto? input)
    {
        if (input is null)
        {
            return new Address("N/A", "N/A", string.Empty, "US", "00000");
        }

        return new Address(
            string.IsNullOrWhiteSpace(input.Street) ? "N/A" : input.Street.Trim(),
            string.IsNullOrWhiteSpace(input.City) ? "N/A" : input.City.Trim(),
            input.State?.Trim() ?? string.Empty,
            string.IsNullOrWhiteSpace(input.Country) ? "US" : input.Country.Trim(),
            string.IsNullOrWhiteSpace(input.ZipCode) ? "00000" : input.ZipCode.Trim());
    }
}
