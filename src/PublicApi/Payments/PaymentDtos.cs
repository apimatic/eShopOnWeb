using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class BillingAddressDto
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>ISO 3166-1 alpha-2, e.g. US</summary>
    public string? CountryCode { get; set; }
}

/// <summary>Card details as sent by the caller. Never stored or logged; converted to a <see cref="CardInput"/>.</summary>
public class CardDto
{
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    /// <summary>YYYY-MM or MM/YY(YY)</summary>
    public string? Expiry { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    public override string ToString() => "CardDto(redacted)";

    public CardInput ToInput()
    {
        var number = new string((Number ?? CardNumber ?? "").Where(char.IsDigit).ToArray());
        if (number.Length is < 12 or > 19)
            throw new PaymentException(400, "invalid_card", "A valid card number is required.");
        var code = SecurityCode ?? Cvv ?? Cvc;
        if (string.IsNullOrWhiteSpace(code))
            throw new PaymentException(400, "invalid_card", "A security code is required.");
        return new CardInput
        {
            Name = Name ?? CardholderName,
            Number = number,
            Expiry = NormalizeExpiry(),
            SecurityCode = code.Trim(),
            BillingAddress = BillingAddress is null ? null : new BillingAddressInput
            {
                AddressLine1 = BillingAddress.AddressLine1,
                AddressLine2 = BillingAddress.AddressLine2,
                City = BillingAddress.City,
                State = BillingAddress.State,
                PostalCode = BillingAddress.PostalCode,
                CountryCode = BillingAddress.CountryCode
            }
        };
    }

    private string NormalizeExpiry()
    {
        int month, year;
        if (ExpiryMonth is not null && ExpiryYear is not null)
        {
            month = ExpiryMonth.Value; year = ExpiryYear.Value;
        }
        else if (!string.IsNullOrWhiteSpace(Expiry))
        {
            var parts = Expiry.Trim().Split('-', '/');
            if (parts.Length != 2 || !int.TryParse(parts[0], out var a) || !int.TryParse(parts[1], out var b))
                throw new PaymentException(400, "invalid_card", "Expiry must be YYYY-MM or MM/YY.");
            if (parts[0].Length == 4) { year = a; month = b; } else { month = a; year = b; }
        }
        else throw new PaymentException(400, "invalid_card", "An expiry date is required.");
        if (year < 100) year += 2000;
        if (month is < 1 or > 12 || year < 2000 || year > 2100)
            throw new PaymentException(400, "invalid_card", "Expiry is not a valid date.");
        return $"{year:D4}-{month:D2}";
    }
}

public static class PaymentViews
{
    public static string UserName(this ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name ?? throw new PaymentException(401, "unauthenticated", "No identity.");

    public static object Payment(OrderPayment p) => new
    {
        state = p.State,
        currency = p.Currency,
        amount = p.Amount,
        paymentMethodId = p.PaymentMethodId,
        card = p.CardLastDigits is null ? null : new { brand = p.CardBrand, lastDigits = p.CardLastDigits },
        paypalOrderId = p.PayPalOrderId,
        authorization = p.AuthorizationId is null ? null : new
        {
            id = p.AuthorizationId,
            status = p.AuthorizationStatus,
            expiresAt = p.AuthorizationExpiresAt
        },
        capture = p.CaptureId is null ? null : new
        {
            id = p.CaptureId,
            status = p.CaptureStatus,
            amount = p.CapturedAmount,
            paypalFee = p.PayPalFee,
            netAmount = p.NetAmount,
            capturedAt = p.CapturedAt
        },
        refundedAmount = p.RefundedAmount
    };

    public static object OrderView(Order o, OrderPayment p) => new
    {
        orderId = o.Id,
        orderDate = o.OrderDate,
        total = o.Total(),
        items = o.OrderItems.Select(i => new
        {
            catalogItemId = i.ItemOrdered.CatalogItemId,
            productName = i.ItemOrdered.ProductName,
            unitPrice = i.UnitPrice,
            quantity = i.Units
        }),
        state = p.State,
        payment = Payment(p)
    };

    public static object Refund(PaymentRefund r, OrderPayment p) => new
    {
        refundId = r.PayPalRefundId,
        orderId = r.OrderId,
        amount = r.Amount,
        status = r.Status,
        idempotencyKey = r.IdempotencyKey,
        orderState = p.State,
        refundedAmount = p.RefundedAmount,
        remainingRefundable = (p.CapturedAmount ?? 0m) - p.RefundedAmount
    };

    public static object Card(SavedPaymentMethod m) => new
    {
        paymentMethodId = m.VaultId,
        brand = m.Brand,
        lastDigits = m.LastDigits,
        expiry = m.Expiry,
        cardholderName = m.CardholderName,
        displayName = $"{m.Brand ?? "Card"} ending in {m.LastDigits}",
        createdAt = m.CreatedAt
    };
}
