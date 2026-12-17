using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class CreateOrderRequest : BaseRequest
{
    public List<OrderItemRequest>? Items { get; set; }
    public List<OrderItemRequest>? OrderItems { get; set; }
    public List<OrderItemRequest>? Cart { get; set; }
    public List<OrderItemRequest>? CatalogItems { get; set; }
    public List<int>? CatalogItemIds { get; set; }
    public List<int>? Quantities { get; set; }
    public int? CatalogItemId { get; set; }
    public int? Quantity { get; set; }
    public ShippingAddressRequest? ShippingAddress { get; set; }
    public ShippingAddressRequest? ShipToAddress { get; set; }
}

public class OrderItemRequest
{
    public int? CatalogItemId { get; set; }
    public int? ItemId { get; set; }
    public int? ProductId { get; set; }
    public int? Id { get; set; }
    public int? Quantity { get; set; }
    public int? Qty { get; set; }
    public int? Units { get; set; }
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

public class BillingAddressRequest
{
    public string? AddressLine1 { get; set; }
    public string? Street { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? State { get; set; }
    public string? AdminArea2 { get; set; }
    public string? City { get; set; }
    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }
}

public class CardDetailsRequest
{
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? ExpiryDate { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
    public BillingAddressRequest? Address { get; set; }
}

public class PayOrderRequest : BaseRequest
{
    public JsonElement? PaymentMethodId { get; set; }
    public JsonElement? SavedPaymentMethodId { get; set; }
    public JsonElement? SavedCardId { get; set; }
    public string? VaultId { get; set; }
    public CardDetailsRequest? Card { get; set; }

    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
}

public class SavePaymentMethodRequest : BaseRequest
{
    public CardDetailsRequest? Card { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
    public string? Alias { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    public string? IdempotencyKey { get; set; }
    public string? Key { get; set; }
    public string? RequestId { get; set; }
    public JsonElement? Amount { get; set; }
    public JsonElement? RefundAmount { get; set; }
    public JsonElement? Value { get; set; }
}

public class RefundOrderResponse
{
    public int OrderId { get; set; }
    public string RefundId { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string? Status { get; set; }
    public System.DateTimeOffset CreatedAt { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal CapturedAmount { get; set; }
    public decimal TotalRefundedAmount { get; set; }
    public decimal RemainingRefundableAmount { get; set; }
}

public class MyOrdersResponse
{
    public List<Microsoft.eShopWeb.ApplicationCore.Payments.OrderView> Orders { get; set; } = new();
}

public class ListPaymentMethodsResponse
{
    public List<Microsoft.eShopWeb.ApplicationCore.Payments.SavedCardView> PaymentMethods { get; set; } = new();
}

public class DeletePaymentMethodResponse
{
    public int PaymentMethodId { get; set; }
    public bool Deleted { get; set; } = true;
}
