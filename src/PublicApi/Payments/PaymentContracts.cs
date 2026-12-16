using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentAddressDto
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? PostalCode { get; set; }
    public string CountryCode { get; set; } = "US";
}

public class CardDetailsRequest
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public PaymentAddressDto? BillingAddress { get; set; }
}

public class ShippingAddressRequest
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

public class PlaceOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class PlaceOrderRequest : BaseRequest
{
    public List<PlaceOrderItemRequest> Items { get; set; } = new();
    public ShippingAddressRequest? ShippingAddress { get; set; }
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
}

public class PlaceOrderResponse : BaseResponse
{
    public PlaceOrderResponse() { }
    public PlaceOrderResponse(Guid correlationId) : base(correlationId) { }

    public int OrderId { get; set; }
    public string Status { get; set; } = "AwaitingPayment";
    public string PaymentStatus { get; set; } = "AwaitingPayment";
    public string FulfilmentStatus { get; set; } = "NotFulfilled";
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public List<OrderItemDto> Items { get; set; } = new();
}

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
    public decimal LineTotal { get; set; }
}

public class PayOrderRequest : BaseRequest
{
    public CardDetailsRequest? Card { get; set; }
    public int? PaymentMethodId { get; set; }

    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public PaymentAddressDto? BillingAddress { get; set; }
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
}

public class SaveCardRequest : BaseRequest
{
    public CardDetailsRequest? Card { get; set; }

    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public PaymentAddressDto? BillingAddress { get; set; }
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
}

public class SaveCardResponse : BaseResponse
{
    public SaveCardResponse() { }
    public SaveCardResponse(Guid correlationId) : base(correlationId) { }

    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class SavedCardDto
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? Name { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentMethodsResponse : BaseResponse
{
    public PaymentMethodsResponse() { }
    public PaymentMethodsResponse(Guid correlationId) : base(correlationId) { }

    public List<SavedCardDto> PaymentMethods { get; set; } = new();
}

public class DeletePaymentMethodResponse : BaseResponse
{
    public DeletePaymentMethodResponse() { }
    public DeletePaymentMethodResponse(Guid correlationId) : base(correlationId) { }

    public int PaymentMethodId { get; set; }
    public string Status { get; set; } = "Deleted";
}

public class RefundDto
{
    public string? RefundId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public class PaymentStateResponse : BaseResponse
{
    public PaymentStateResponse() { }
    public PaymentStateResponse(Guid correlationId) : base(correlationId) { }

    public int OrderId { get; set; }
    public string OrderStatus { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public decimal OrderTotal { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
    public string? Message { get; set; }
}

public class OrderSummaryDto
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfilmentStatus { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
    public List<OrderItemDto> Items { get; set; } = new();
}

public class MyOrdersResponse : BaseResponse
{
    public MyOrdersResponse() { }
    public MyOrdersResponse(Guid correlationId) : base(correlationId) { }

    public List<OrderSummaryDto> Orders { get; set; } = new();
}

public class RefundOrderRequest : BaseRequest
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
    [JsonIgnore]
    public bool IsAdmin { get; set; }
    [JsonIgnore]
    public string? HeaderIdempotencyKey { get; set; }
}

public class OrderActionRequest : BaseRequest
{
    public OrderActionRequest() { }
    public OrderActionRequest(int orderId) { OrderId = orderId; }
    public int OrderId { get; set; }
}

public class MyOrdersRequest : BaseRequest
{
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
}

public class ReconciliationRequest : BaseRequest
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
}

public class DeletePaymentMethodRequest : BaseRequest
{
    public DeletePaymentMethodRequest() { }
    public DeletePaymentMethodRequest(int paymentMethodId) { PaymentMethodId = paymentMethodId; }
    public int PaymentMethodId { get; set; }
    [JsonIgnore]
    public string BuyerId { get; set; } = string.Empty;
}

public class RefundResponse : BaseResponse
{
    public RefundResponse() { }
    public RefundResponse(Guid correlationId) : base(correlationId) { }

    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal TotalRefunded { get; set; }
    public decimal RefundableAmount { get; set; }
    public string OrderStatus { get; set; } = string.Empty;
}

public class ReconciliationTransactionDto
{
    public string? TransactionId { get; set; }
    public string? PaypalReferenceId { get; set; }
    public string? PaypalReferenceIdType { get; set; }
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public string? TransactionDate { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public int? MatchedOrderId { get; set; }
    public bool Matched { get; set; }
}

public class ReconciliationOrderDto
{
    public int OrderId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public List<string> RefundIds { get; set; } = new();
    public List<string> MatchedTransactionIds { get; set; } = new();
    public bool Matched { get; set; }
}

public class ReconciliationMatchDto
{
    public int OrderId { get; set; }
    public string TransactionId { get; set; } = string.Empty;
    public string? EventCode { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
}

public class ReconciliationResponse : BaseResponse
{
    public ReconciliationResponse() { }
    public ReconciliationResponse(Guid correlationId) : base(correlationId) { }

    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public int PayPalTransactionCount { get; set; }
    public int EshopOrderCount { get; set; }
    public List<ReconciliationTransactionDto> PayPalTransactions { get; set; } = new();
    public List<ReconciliationOrderDto> EshopOrders { get; set; } = new();
    public List<ReconciliationTransactionDto> UnmatchedPayPalTransactions { get; set; } = new();
    public List<ReconciliationOrderDto> UnmatchedEshopOrders { get; set; } = new();
    public List<ReconciliationMatchDto> Matches { get; set; } = new();
    public bool Truncated { get; set; }
    public int PagesRetrieved { get; set; }
    public int WindowsProcessed { get; set; }
    public string? Warning { get; set; }
}
