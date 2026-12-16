using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItemRequest> Items { get; set; } = new();
    public BillingAddressInput? ShippingAddress { get; set; }
}

public class CreateOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; }
}

public class CreateOrderResponse : BaseResponse
{
    public CreateOrderResponse(Guid correlationId) : base(correlationId) { }
    public CreateOrderResponse() { }

    public int OrderId { get; set; }
    public string Status { get; set; } = string.Empty;
    public string PaymentState { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset OrderDate { get; set; }
}

public class PayOrderRequest : BaseRequest
{
    public CardInput? Card { get; set; }
    public int? PaymentMethodId { get; set; }
    public int? SavedCardId { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? CardExpiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public CardInput? GetFlatCard()
    {
        if (string.IsNullOrWhiteSpace(CardNumber) && string.IsNullOrWhiteSpace(Expiry) && string.IsNullOrWhiteSpace(CardExpiry)
            && string.IsNullOrWhiteSpace(SecurityCode) && string.IsNullOrWhiteSpace(Cvv) && string.IsNullOrWhiteSpace(Name)
            && string.IsNullOrWhiteSpace(CardholderName) && BillingAddress is null)
        {
            return null;
        }

        return new CardInput
        {
            Number = CardNumber,
            Expiry = Expiry ?? CardExpiry,
            SecurityCode = SecurityCode ?? Cvv,
            Cvv = Cvv,
            Name = Name ?? CardholderName,
            CardholderName = CardholderName,
            BillingAddress = BillingAddress
        };
    }
}

public class PaymentResultResponse : BaseResponse
{
    public PaymentResultResponse(Guid correlationId) : base(correlationId) { }
    public PaymentResultResponse() { }

    public int OrderId { get; set; }
    public string PaymentState { get; set; } = string.Empty;
    public string FulfilmentState { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? AuthorizationExpiresAt { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal? RefundedAmount { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public bool Reauthorized { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
}

public class RefundResponse : BaseResponse
{
    public RefundResponse(Guid correlationId) : base(correlationId) { }
    public RefundResponse() { }

    public string RefundId { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal TotalRefundedAmount { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
}

public class MyOrderResponse
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentState { get; set; } = string.Empty;
    public string FulfilmentState { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? InvoiceId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public string? CaptureId { get; set; }
    public string? CaptureStatus { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public decimal RefundedAmount { get; set; }
    public List<MyOrderRefundResponse> Refunds { get; set; } = new();
}

public class MyOrderRefundResponse
{
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public class SavePaymentMethodRequest : BaseRequest
{
    public CardInput? Card { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? CardExpiry { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public CardInput? GetFlatCard()
    {
        if (string.IsNullOrWhiteSpace(CardNumber) && string.IsNullOrWhiteSpace(Expiry) && string.IsNullOrWhiteSpace(CardExpiry)
            && string.IsNullOrWhiteSpace(SecurityCode) && string.IsNullOrWhiteSpace(Cvv) && string.IsNullOrWhiteSpace(Name)
            && string.IsNullOrWhiteSpace(CardholderName) && BillingAddress is null)
        {
            return null;
        }

        return new CardInput
        {
            Number = CardNumber,
            Expiry = Expiry ?? CardExpiry,
            SecurityCode = SecurityCode ?? Cvv,
            Cvv = Cvv,
            Name = Name ?? CardholderName,
            CardholderName = CardholderName,
            BillingAddress = BillingAddress
        };
    }
}

public class PaymentMethodResponse : BaseResponse
{
    public PaymentMethodResponse(Guid correlationId) : base(correlationId) { }
    public PaymentMethodResponse() { }

    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
