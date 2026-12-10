using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

internal static class PaymentResponseMapper
{
    public static PaymentStateResponse ToResponse(PaymentStateDto dto)
    {
        return new PaymentStateResponse
        {
            OrderId = dto.OrderId,
            OrderStatus = dto.OrderStatus,
            PaymentStatus = dto.PaymentStatus,
            Currency = dto.Currency,
            Amount = dto.Amount,
            PayPalOrderId = dto.PayPalOrderId,
            AuthorizationId = dto.AuthorizationId,
            AuthorizationStatus = dto.AuthorizationStatus,
            AuthorizationExpiresAt = dto.AuthorizationExpiresAt,
            CaptureId = dto.CaptureId,
            CaptureStatus = dto.CaptureStatus,
            CapturedAmount = dto.CapturedAmount,
            PayPalFee = dto.PayPalFee,
            NetAmount = dto.NetAmount,
            RefundedAmount = dto.RefundedAmount
        };
    }

    public static OrderSummaryResponse ToResponse(OrderSummaryDto dto)
    {
        return new OrderSummaryResponse
        {
            OrderId = dto.OrderId,
            OrderDate = dto.OrderDate,
            Total = dto.Total,
            OrderStatus = dto.OrderStatus,
            ItemCount = dto.ItemCount,
            Payment = dto.Payment is null ? null : ToResponse(dto.Payment)
        };
    }

    public static RefundOrderResponse ToResponse(RefundDto dto)
    {
        return new RefundOrderResponse
        {
            OrderId = dto.OrderId,
            RefundId = dto.RefundId,
            Amount = dto.Amount,
            Currency = dto.Currency,
            Status = dto.Status
        };
    }

    public static ReconciliationResponse ToResponse(ReconciliationReport report)
    {
        var response = new ReconciliationResponse
        {
            From = report.From,
            To = report.To,
            Currency = report.Currency,
            PagesRead = report.PagesRead,
            TotalPages = report.TotalPages,
            Truncated = report.Truncated
        };

        response.Items.AddRange(report.Items.Select(item => new ReconciliationItemResponse
        {
            PayPalTransactionId = item.PayPalTransactionId,
            PayPalReferenceId = item.PayPalReferenceId,
            EventCode = item.EventCode,
            Status = item.Status,
            Amount = item.Amount,
            Fee = item.Fee,
            Currency = item.Currency,
            InitiatedAt = item.InitiatedAt,
            MatchedOrderId = item.MatchedOrderId,
            MatchStatus = item.MatchStatus
        }));

        return response;
    }
}
