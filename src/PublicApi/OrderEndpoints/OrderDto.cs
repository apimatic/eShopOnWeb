using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class OrderDto
{
    public int OrderId { get; set; }
    public DateTimeOffset OrderDate { get; set; }

    /// <summary>AwaitingPayment, PaymentAuthorized, Fulfilled or Cancelled.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Summary of where the money is: NONE, AUTHORIZED, CAPTURED, PARTIALLY_REFUNDED, REFUNDED, VOIDED.</summary>
    public string PaymentStatus { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public List<OrderItemDto> Items { get; set; } = new();
    public ShipToAddressDto? ShipToAddress { get; set; }
    public PaymentDto? Payment { get; set; }
    public DateTimeOffset? FulfilledAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }

    public static OrderDto From(Order order, string defaultCurrency)
    {
        var payment = order.Payment;
        return new OrderDto
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Status = order.Status.ToString(),
            PaymentStatus = Summarize(order),
            Total = order.Total(),
            Currency = payment?.Currency ?? defaultCurrency,
            Items = order.OrderItems.Select(i => new OrderItemDto
            {
                CatalogItemId = i.ItemOrdered.CatalogItemId,
                ProductName = i.ItemOrdered.ProductName,
                PictureUri = i.ItemOrdered.PictureUri,
                UnitPrice = i.UnitPrice,
                Units = i.Units,
            }).ToList(),
            ShipToAddress = order.ShipToAddress is null || string.IsNullOrEmpty(order.ShipToAddress.Street)
                ? null
                : new ShipToAddressDto
                {
                    Street = order.ShipToAddress.Street,
                    City = order.ShipToAddress.City,
                    State = order.ShipToAddress.State,
                    Country = order.ShipToAddress.Country,
                    ZipCode = order.ShipToAddress.ZipCode,
                },
            Payment = payment is null ? null : PaymentDto.From(payment),
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
        };
    }

    private static string Summarize(Order order)
    {
        var payment = order.Payment;
        if (payment is null || order.Status == OrderStatus.AwaitingPayment)
        {
            return "NONE";
        }

        if (order.Status == OrderStatus.Cancelled)
        {
            return "VOIDED";
        }

        if (!payment.IsCaptured)
        {
            return "AUTHORIZED";
        }

        if (payment.RefundedAmount <= 0m)
        {
            return "CAPTURED";
        }

        return payment.RefundableAmount > 0m ? "PARTIALLY_REFUNDED" : "REFUNDED";
    }
}

public class OrderItemDto
{
    public int CatalogItemId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public string PictureUri { get; set; } = string.Empty;
    public decimal UnitPrice { get; set; }
    public int Units { get; set; }
}

public class ShipToAddressDto
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}

/// <summary>The PayPal-side state of an order's payment, as PayPal last reported it.</summary>
public class PaymentDto
{
    public string Provider { get; set; } = string.Empty;
    public string PayPalOrderId { get; set; } = string.Empty;
    public string InvoiceId { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal AuthorizedAmount { get; set; }
    public PaymentCardDto Card { get; set; } = new();
    public AuthorizationDto Authorization { get; set; } = new();
    public CaptureDto? Capture { get; set; }
    public List<RefundDto> Refunds { get; set; } = new();
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount { get; set; }

    public static PaymentDto From(OrderPayment payment) => new()
    {
        Provider = payment.Provider,
        PayPalOrderId = payment.ProviderOrderId,
        InvoiceId = payment.InvoiceId,
        Currency = payment.Currency,
        AuthorizedAmount = payment.AuthorizedAmount,
        Card = new PaymentCardDto
        {
            PaymentMethodId = payment.PaymentMethodId,
            Brand = payment.CardBrand,
            LastDigits = payment.CardLastDigits,
        },
        Authorization = new AuthorizationDto
        {
            Id = payment.AuthorizationId,
            OriginalId = payment.OriginalAuthorizationId,
            Status = payment.AuthorizationStatus,
            AuthorizedAt = payment.AuthorizedAt,
            HonorPeriodEndsAt = payment.HonorPeriodStartedAt + OrderPaymentService.HonorPeriod,
            ExpiresAt = payment.AuthorizationExpiresAt,
            ReauthorizationCount = payment.ReauthorizationCount,
            VoidedAt = payment.VoidedAt,
        },
        Capture = payment.CaptureId is null
            ? null
            : new CaptureDto
            {
                Id = payment.CaptureId,
                Status = payment.CaptureStatus,
                CapturedAmount = payment.CapturedAmount,
                PayPalFee = payment.ProviderFee,
                NetAmount = payment.NetAmount,
                CapturedAt = payment.CapturedAt,
            },
        Refunds = payment.Refunds.OrderBy(r => r.CreatedAt).Select(RefundDto.From).ToList(),
        RefundedAmount = payment.RefundedAmount,
        RefundableAmount = payment.RefundableAmount,
    };
}

public class PaymentCardDto
{
    public int? PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
}

public class AuthorizationDto
{
    public string Id { get; set; } = string.Empty;
    public string OriginalId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset AuthorizedAt { get; set; }
    public DateTimeOffset HonorPeriodEndsAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public int ReauthorizationCount { get; set; }
    public DateTimeOffset? VoidedAt { get; set; }
}

public class CaptureDto
{
    public string Id { get; set; } = string.Empty;
    public string? Status { get; set; }
    public decimal? CapturedAmount { get; set; }
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
    public DateTimeOffset? CapturedAt { get; set; }
}

public class RefundDto
{
    public string RefundId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }

    public static RefundDto From(PaymentRefund refund) => new()
    {
        RefundId = refund.ProviderRefundId,
        Amount = refund.Amount,
        Currency = refund.Currency,
        Status = refund.Status,
        IdempotencyKey = refund.IdempotencyKey,
        CreatedAt = refund.CreatedAt,
    };
}

/// <summary>A response carrying one order (its id at the top level).</summary>
public class OrderResponse : BaseResponse
{
    public OrderResponse(Guid correlationId, OrderDto order) : base(correlationId)
    {
        Order = order;
        OrderId = order.OrderId;
    }

    public OrderResponse()
    {
    }

    public int OrderId { get; set; }
    public OrderDto Order { get; set; } = new();
}
