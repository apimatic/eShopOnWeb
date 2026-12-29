using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PaymentCardDto
{
    public string? Number { get; set; }
    public int ExpiryMonth { get; set; }
    public int ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? NameOnCard { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    public CardDetails ToCardDetails() => new()
    {
        Number = (Number ?? "").Replace(" ", "").Replace("-", ""),
        ExpiryMonth = ExpiryMonth,
        ExpiryYear = ExpiryYear,
        SecurityCode = SecurityCode ?? "",
        NameOnCard = NameOnCard,
        Billing = BillingAddress is null ? null : new BillingAddress
        {
            AddressLine1 = BillingAddress.AddressLine1,
            City = BillingAddress.City,
            State = BillingAddress.State,
            PostalCode = BillingAddress.PostalCode,
            CountryCode = string.IsNullOrWhiteSpace(BillingAddress.CountryCode) ? "US" : BillingAddress.CountryCode!
        }
    };

    // Never let a card end up in a log line through ToString().
    public override string ToString() => "PaymentCardDto(redacted)";
}

public class BillingAddressDto
{
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public record OrderItemDto(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record CaptureDto(string? CaptureId, string? Status, decimal? CapturedAmount, decimal? PayPalFee, decimal? NetAmount, DateTimeOffset? CapturedAt);
public record RefundDto(string? RefundId, string IdempotencyKey, decimal Amount, string Status, DateTimeOffset CreatedAt);
public record PaymentDto(
    string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, decimal Amount, string Currency,
    DateTimeOffset? AuthorizedAt, DateTimeOffset? AuthorizationExpiresAt, string? CardBrand, string? CardLastDigits,
    CaptureDto? Capture, IReadOnlyList<RefundDto> Refunds, decimal RefundedTotal, decimal RefundableRemaining);
public record OrderDto(int OrderId, string Status, decimal Total, string Currency, DateTimeOffset OrderDate,
    IReadOnlyList<OrderItemDto> Items, PaymentDto? Payment);
public record SavedCardDto(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? NameOnCard, DateTimeOffset CreatedAt);

public static class PaymentMappings
{
    public static string BuyerId(this ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new InvalidOperationException("The token carries no user name.");

    public static OrderDto ToDto(this OrderWithPayment o, string currency)
    {
        var order = o.Order;
        var payment = o.Payment;
        var total = PayPalMoney.Round(order.Total(), currency);
        PaymentDto? dto = null;
        if (payment is not null)
        {
            var active = payment.Refunds.Where(r => r.Status is not ("FAILED" or "CANCELLED")).ToList();
            var refunded = active.Sum(r => r.Amount);
            dto = new PaymentDto(payment.PayPalOrderId, payment.AuthorizationId, payment.AuthorizationStatus, payment.Amount, payment.Currency,
                payment.AuthorizedAt, payment.AuthorizationExpiresAt, payment.CardBrand, payment.CardLastDigits,
                payment.CaptureId is null ? null : new CaptureDto(payment.CaptureId, payment.CaptureStatus, payment.CapturedAmount, payment.PayPalFee, payment.NetAmount, payment.CapturedAt),
                payment.Refunds.OrderBy(r => r.Id).Select(r => r.ToDto()).ToList(),
                refunded,
                Math.Max(0m, (payment.CapturedAmount ?? 0m) - refunded));
        }
        return new OrderDto(order.Id, order.Status.ToString(), total, currency, order.OrderDate,
            order.OrderItems.Select(i => new OrderItemDto(i.ItemOrdered.CatalogItemId, i.ItemOrdered.ProductName, i.UnitPrice, i.Units)).ToList(), dto);
    }

    public static RefundDto ToDto(this PaymentRefund r) => new(r.PayPalRefundId, r.IdempotencyKey, r.Amount, r.Status, r.CreatedAt);

    public static SavedCardDto ToDto(this SavedPaymentMethod m) => new(m.PublicId, m.Brand, m.LastDigits, m.Expiry, m.NameOnCard, m.CreatedAt);
}
