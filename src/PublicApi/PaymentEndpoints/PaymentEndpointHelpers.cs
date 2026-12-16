using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class PaymentEndpointHelpers
{
    public static string GetUserId(HttpContext httpContext)
    {
        var user = httpContext.User;
        var userId = user.FindFirstValue(ClaimTypes.Name)
            ?? user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? user.FindFirstValue("sub")
            ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new PaymentOperationException("Authenticated shopper identity is missing.", 401, "UNAUTHENTICATED");
        }
        return userId!;
    }

    public static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    public static List<OrderItemInput> ResolveItems(CreateOrderRequest request)
    {
        var source = request.Items ?? request.OrderItems ?? new List<OrderItemRequest>();
        return source.Select(i => new OrderItemInput
        {
            CatalogItemId = i.CatalogItemId ?? i.Id ?? 0,
            Quantity = i.Quantity ?? i.Units ?? 0
        }).ToList();
    }

    public static Address? ResolveAddress(ShippingAddressRequest? address)
    {
        if (address == null)
        {
            return null;
        }

        return new Address(
            FirstNonEmpty(address.Street, address.AddressLine1) ?? "2211 N First Street",
            FirstNonEmpty(address.City, address.AdminArea2) ?? "San Jose",
            FirstNonEmpty(address.State, address.AdminArea1) ?? "CA",
            FirstNonEmpty(address.Country, address.CountryCode) ?? "US",
            FirstNonEmpty(address.ZipCode, address.PostalCode, address.Zip) ?? "95131");
    }

    public static BillingAddressInput? ResolveBillingAddress(BillingAddressRequest? address)
    {
        if (address == null)
        {
            return null;
        }

        return new BillingAddressInput
        {
            AddressLine1 = FirstNonEmpty(address.AddressLine1, address.Street),
            AddressLine2 = FirstNonEmpty(address.AddressLine2),
            City = FirstNonEmpty(address.City, address.AdminArea2),
            State = FirstNonEmpty(address.State, address.AdminArea1),
            Country = FirstNonEmpty(address.Country, address.CountryCode),
            PostalCode = FirstNonEmpty(address.PostalCode, address.ZipCode, address.Zip)
        };
    }

    private static string? ComposeExpiry(int? month, int? year) =>
        month.HasValue && year.HasValue ? $"{year.Value:D4}-{month.Value:D2}" : null;

    public static CardDetailsInput? ResolveCard(PayOrderRequest request)
    {
        var card = request.Card ?? request.CardDetails;
        var number = FirstNonEmpty(card?.Number, card?.CardNumber, request.CardNumber, request.Number);
        var expiry = FirstNonEmpty(
            card?.Expiry, card?.Expiration, card?.ExpiryDate,
            ComposeExpiry(card?.ExpiryMonth, card?.ExpiryYear),
            ComposeExpiry(card?.ExpirationMonth, card?.ExpirationYear),
            request.Expiry, request.Expiration, request.ExpiryDate,
            ComposeExpiry(request.ExpiryMonth, request.ExpiryYear),
            ComposeExpiry(request.ExpirationMonth, request.ExpirationYear));
        var securityCode = FirstNonEmpty(card?.SecurityCode, card?.Cvc, card?.Cvv, request.SecurityCode, request.Cvc, request.Cvv);
        var name = FirstNonEmpty(card?.Name, card?.CardholderName, request.Name, request.CardholderName);
        var billing = ResolveBillingAddress(card?.BillingAddress ?? request.BillingAddress);

        if (number == null && expiry == null && securityCode == null && name == null && billing == null)
        {
            return null;
        }

        return new CardDetailsInput
        {
            Number = number,
            Expiry = expiry,
            SecurityCode = securityCode,
            Name = name,
            BillingAddress = billing
        };
    }

    public static CardDetailsInput ResolveCard(SavePaymentMethodRequest request)
    {
        var card = request.Card ?? request.CardDetails;
        return new CardDetailsInput
        {
            Number = FirstNonEmpty(card?.Number, card?.CardNumber, request.CardNumber, request.Number),
            Expiry = FirstNonEmpty(
                card?.Expiry, card?.Expiration, card?.ExpiryDate,
                ComposeExpiry(card?.ExpiryMonth, card?.ExpiryYear),
                ComposeExpiry(card?.ExpirationMonth, card?.ExpirationYear),
                request.Expiry, request.Expiration, request.ExpiryDate,
                ComposeExpiry(request.ExpiryMonth, request.ExpiryYear),
                ComposeExpiry(request.ExpirationMonth, request.ExpirationYear)),
            SecurityCode = FirstNonEmpty(card?.SecurityCode, card?.Cvc, card?.Cvv, request.SecurityCode, request.Cvc, request.Cvv),
            Name = FirstNonEmpty(card?.Name, card?.CardholderName, request.Name, request.CardholderName),
            BillingAddress = ResolveBillingAddress(card?.BillingAddress ?? request.BillingAddress)
        };
    }

    public static bool TryParseIsoDate(string? value, out DateTimeOffset result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim();
        var styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, styles, out result))
        {
            return true;
        }

        var lastSpace = text.LastIndexOf(' ');
        if (lastSpace > 0)
        {
            var repaired = text[..lastSpace] + "+" + text[(lastSpace + 1)..];
            if (DateTimeOffset.TryParse(repaired, System.Globalization.CultureInfo.InvariantCulture, styles, out result))
            {
                return true;
            }
        }

        return false;
    }

    public static OrderDto ToOrderDto(Order order)
    {
        var total = order.Total();
        var refundable = order.RefundableAmount();
        var refunds = order.Refunds
            .OrderBy(r => r.CreatedAt)
            .Select(ToRefundDto)
            .ToList();

        var dto = new OrderDto
        {
            OrderId = order.Id,
            Status = order.Status.ToString(),
            OrderDate = order.OrderDate,
            Total = total,
            Currency = order.Currency,
            PaymentStatus = order.CaptureStatus ?? order.AuthorizationStatus ?? order.Status.ToString(),
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.AuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            AuthorizedAt = order.AuthorizedAt,
            ReauthorizedAt = order.ReauthorizedAt,
            CaptureId = order.CaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RefundableAmount = refundable,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            CardBrand = order.PaymentCardBrand,
            CardLast4 = order.PaymentCardLast4,
            SavedPaymentMethodId = order.SavedPaymentMethodId,
            Items = order.OrderItems.Select(i => new OrderItemDto
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                UnitPrice = i.UnitPrice,
                Quantity = i.Units
            }).ToList(),
            Refunds = refunds,
            Payment = new PaymentStateDto
            {
                Status = order.Status.ToString(),
                Currency = order.Currency,
                PayPalOrderId = order.PayPalOrderId,
                AuthorizationId = order.AuthorizationId,
                AuthorizationStatus = order.AuthorizationStatus,
                AuthorizationExpiresAt = order.AuthorizationExpiresAt,
                AuthorizedAt = order.AuthorizedAt,
                ReauthorizedAt = order.ReauthorizedAt,
                CaptureId = order.CaptureId,
                CaptureStatus = order.CaptureStatus,
                CapturedAmount = order.CapturedAmount,
                PayPalFee = order.PayPalFee,
                NetAmount = order.NetAmount,
                RefundedAmount = order.RefundedAmount,
                RefundableAmount = refundable,
                CardBrand = order.PaymentCardBrand,
                CardLast4 = order.PaymentCardLast4,
                SavedPaymentMethodId = order.SavedPaymentMethodId,
                Refunds = refunds
            }
        };
        return dto;
    }

    public static RefundDto ToRefundDto(PaymentRefund refund)
    {
        return new RefundDto
        {
            PaymentRefundId = refund.Id,
            RefundId = refund.PayPalRefundId,
            PayPalRefundId = refund.PayPalRefundId,
            Amount = refund.Amount,
            Currency = refund.Currency,
            Status = refund.Status,
            IdempotencyKey = refund.IdempotencyKey,
            Note = refund.Note,
            PayPalFee = refund.PayPalFee,
            NetAmount = refund.NetAmount,
            CreatedAt = refund.CreatedAt
        };
    }

    public static PayPalTransactionDto ToTransactionDto(PayPalTransactionRecord tx)
    {
        return new PayPalTransactionDto
        {
            TransactionId = tx.TransactionId,
            TransactionStatus = tx.TransactionStatus,
            TransactionEventCode = tx.TransactionEventCode,
            InitiationDate = tx.InitiationDate,
            UpdatedDate = tx.UpdatedDate,
            Amount = tx.Amount,
            Currency = tx.Currency,
            FeeAmount = tx.FeeAmount,
            InvoiceId = tx.InvoiceId,
            CustomField = tx.CustomField,
            PayPalReferenceId = tx.PayPalReferenceId,
            ReferenceIdType = tx.ReferenceIdType,
            InstrumentType = tx.InstrumentType,
            InstrumentSubType = tx.InstrumentSubType
        };
    }

    public static ReconciliationOrderDto ToReconciliationOrderDto(Order order)
    {
        return new ReconciliationOrderDto
        {
            OrderId = order.Id,
            BuyerId = order.BuyerId,
            Status = order.Status.ToString(),
            Total = order.Total(),
            Currency = order.Currency,
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.AuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            CaptureId = order.CaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            AuthorizedAt = order.AuthorizedAt,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            Refunds = order.Refunds.OrderBy(r => r.CreatedAt).Select(ToRefundDto).ToList()
        };
    }
}
