using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Services;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? Line1 { get; set; }
    public string? Street { get; set; }
    [JsonPropertyName("address_line_1")]
    public string? AddressLine1Snake { get; set; }

    public string? AddressLine2 { get; set; }
    public string? Line2 { get; set; }
    [JsonPropertyName("address_line_2")]
    public string? AddressLine2Snake { get; set; }

    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    [JsonPropertyName("admin_area_2")]
    public string? AdminArea2Snake { get; set; }

    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    [JsonPropertyName("admin_area_1")]
    public string? AdminArea1Snake { get; set; }

    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? Zip { get; set; }
    [JsonPropertyName("postal_code")]
    public string? PostalCodeSnake { get; set; }

    public string? CountryCode { get; set; }
    public string? Country { get; set; }
    [JsonPropertyName("country_code")]
    public string? CountryCodeSnake { get; set; }
}

public class CardDetailsInput
{
    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    [JsonPropertyName("card_number")]
    public string? CardNumberSnake { get; set; }

    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? ExpiryMonth { get; set; }
    public string? ExpMonth { get; set; }
    public string? ExpiryYear { get; set; }
    public string? ExpYear { get; set; }

    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    [JsonPropertyName("security_code")]
    public string? SecurityCodeSnake { get; set; }

    public string? CardholderName { get; set; }
    public string? Name { get; set; }
    [JsonPropertyName("cardholder_name")]
    public string? CardholderNameSnake { get; set; }

    public BillingAddressInput? BillingAddress { get; set; }
    [JsonPropertyName("billing_address")]
    public BillingAddressInput? BillingAddressSnake { get; set; }
}

public class PaymentSourceInput
{
    public CardDetailsInput? Card { get; set; }
}

public class CreateOrderItemInput
{
    public int CatalogItemId { get; set; }
    public int? Id { get; set; }
    public int? ProductId { get; set; }
    public int Quantity { get; set; }
    public int? Units { get; set; }
}

public class CreateOrderRequest
{
    public List<CreateOrderItemInput>? Items { get; set; }
    public List<CreateOrderItemInput>? OrderItems { get; set; }
    public BillingAddressInput? ShippingAddress { get; set; }

    [JsonIgnore]
    public string ShopperId { get; set; } = string.Empty;
}

public class PayOrderRequest
{
    public int? PaymentMethodId { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public int? SavedCardId { get; set; }
    public int? PaymentMethod { get; set; }
    public int? CardId { get; set; }
    public CardDetailsInput? Card { get; set; }
    public CardDetailsInput? CardDetails { get; set; }
    public PaymentSourceInput? PaymentSource { get; set; }

    // Flat card fields are also accepted for convenience.
    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryMonth { get; set; }
    public string? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? CardholderName { get; set; }
    public string? Name { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }
    public string? IdempotencyKey { get; set; }

    [JsonIgnore]
    public int OrderId { get; set; }

    [JsonIgnore]
    public string ShopperId { get; set; } = string.Empty;
}

public class CreatePaymentMethodRequest : CardDetailsInput
{
    public CardDetailsInput? Card { get; set; }

    [JsonIgnore]
    public string ShopperId { get; set; } = string.Empty;
}

public class RefundOrderRequest
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Key { get; set; }
    public string? NoteToPayer { get; set; }

    [JsonIgnore]
    public int OrderId { get; set; }

    [JsonIgnore]
    public string ShopperId { get; set; } = string.Empty;

    [JsonIgnore]
    public string? HeaderIdempotencyKey { get; set; }
}

public class OrderOperationRequest
{
    [JsonIgnore]
    public int OrderId { get; set; }
}

public class MyOrdersRequest
{
    [JsonIgnore]
    public string ShopperId { get; set; } = string.Empty;
}

public class ListPaymentMethodsRequest
{
    [JsonIgnore]
    public string ShopperId { get; set; } = string.Empty;
}

public class DeletePaymentMethodRequest
{
    [JsonIgnore]
    public int PaymentMethodId { get; set; }

    [JsonIgnore]
    public string ShopperId { get; set; } = string.Empty;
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
    public decimal UnitPrice { get; set; }
    public int Quantity { get; set; }
    public decimal LineTotal { get; set; }
}

public class RefundResponse
{
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
}

public class OrderResponse
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string PaymentState { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? PayPalInvoiceId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
    public List<RefundResponse> Refunds { get; set; } = new();
    public List<OrderItemResponse> Items { get; set; } = new();
}

public class PayOrderResponse
{
    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string PaymentState { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? PayPalInvoiceId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public bool AlreadyAuthorized { get; set; }
}

public class FulfilOrderResponse
{
    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string PaymentState { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? FulfilledAt { get; set; }
    public bool AlreadyFulfilled { get; set; }
}

public class CancelOrderResponse
{
    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string PaymentState { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }
}

public class RefundOrderResponse
{
    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string PaymentState { get; set; } = string.Empty;
    public decimal RefundedAmount { get; set; }
    public decimal? CapturedAmount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
}

public class PaymentMethodResponse
{
    public int PaymentMethodId { get; set; }
    public string Brand { get; set; } = string.Empty;
    public string Last4 { get; set; } = string.Empty;
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class ListPaymentMethodsResponse
{
    public List<PaymentMethodResponse> PaymentMethods { get; set; } = new();
}

public class MyOrdersResponse
{
    public List<OrderResponse> Orders { get; set; } = new();
}

public class ReconciliationTransactionResponse
{
    public string TransactionId { get; set; } = string.Empty;
    public string? ReferenceId { get; set; }
    public string? ReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public string? Status { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Fee { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomId { get; set; }
    public string? Subject { get; set; }
    public int? MatchedOrderId { get; set; }
    public string? MatchedRefundId { get; set; }
    public string MatchReason { get; set; } = string.Empty;
    public bool Matched { get; set; }
}

public class ReconciliationOrderResponse
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public bool MatchedInPayPal { get; set; }
}

public class ReconciliationResponse
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public int PayPalReportedTotalItems { get; set; }
    public int PayPalTransactionCount { get; set; }
    public int OrderCount { get; set; }
    public List<ReconciliationTransactionResponse> PayPalTransactions { get; set; } = new();
    public List<ReconciliationOrderResponse> Orders { get; set; } = new();
    public List<ReconciliationTransactionResponse> PayPalOnlyTransactions { get; set; } = new();
    public List<ReconciliationOrderResponse> EshopOnlyOrders { get; set; } = new();
}

public static class PaymentResponseMapper
{
    public static OrderResponse ToResponse(Order order)
    {
        return new OrderResponse
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = order.Currency,
            PaymentStatus = order.PaymentStatus.ToString(),
            PaymentState = order.PaymentStatus.ToString(),
            FulfillmentStatus = order.FulfillmentStatus.ToString(),
            PayPalOrderId = order.PayPalOrderId,
            PayPalInvoiceId = order.PayPalInvoiceId,
            AuthorizationId = order.PayPalAuthorizationId,
            AuthorizationStatus = order.PayPalAuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            CaptureId = order.PayPalCaptureId,
            CaptureStatus = order.PayPalCaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            Refunds = order.Refunds.Select(r => new RefundResponse
            {
                RefundId = r.PayPalRefundId,
                Amount = r.Amount,
                Currency = r.Currency,
                Status = r.Status,
                CreatedAt = r.CreatedAt,
                IdempotencyKey = r.IdempotencyKey
            }).ToList(),
            Items = order.OrderItems.Select(i => new OrderItemResponse
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Quantity = i.Units,
                LineTotal = i.UnitPrice * i.Units
            }).ToList()
        };
    }

    public static PaymentMethodResponse ToResponse(SavedPaymentMethod method)
    {
        return new PaymentMethodResponse
        {
            PaymentMethodId = method.Id,
            Brand = method.Brand,
            Last4 = method.Last4,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            CreatedAt = method.CreatedAt
        };
    }

    public static ReconciliationTransactionResponse ToResponse(ReconciliationTransactionLine line)
    {
        return new ReconciliationTransactionResponse
        {
            TransactionId = line.Transaction.TransactionId,
            ReferenceId = line.Transaction.PayPalReferenceId,
            ReferenceIdType = line.Transaction.PayPalReferenceIdType,
            EventCode = line.Transaction.TransactionEventCode,
            InitiationDate = line.Transaction.InitiationDate,
            Status = line.Transaction.Status,
            Amount = line.Transaction.Amount,
            Currency = line.Transaction.Currency,
            Fee = line.Transaction.Fee,
            InvoiceId = line.Transaction.InvoiceId,
            CustomId = line.Transaction.CustomField,
            Subject = line.Transaction.Subject,
            MatchedOrderId = line.MatchedOrderId,
            MatchedRefundId = line.MatchedRefundId,
            MatchReason = line.MatchReason,
            Matched = line.MatchedOrderId.HasValue
        };
    }

    public static ReconciliationOrderResponse ToResponse(ReconciliationOrderLine line)
    {
        return new ReconciliationOrderResponse
        {
            OrderId = line.OrderId,
            BuyerId = line.BuyerId,
            OrderDate = line.OrderDate,
            Total = line.Total,
            Currency = line.Currency,
            PaymentStatus = line.PaymentStatus,
            FulfillmentStatus = line.FulfillmentStatus,
            PayPalOrderId = line.PayPalOrderId,
            AuthorizationId = line.AuthorizationId,
            CaptureId = line.CaptureId,
            CapturedAmount = line.CapturedAmount,
            RefundedAmount = line.RefundedAmount,
            MatchedInPayPal = line.MatchedInPayPal
        };
    }
}
