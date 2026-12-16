using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class MyOrdersEndpoint : IEndpoint<IResult, MyOrdersResponse, IOrderPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MyOrdersEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IOrderPaymentService orderPaymentService) =>
            {
                return await HandleAsync(new MyOrdersResponse(), orderPaymentService);
            })
            .Produces<MyOrdersResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(MyOrdersResponse response, IOrderPaymentService orderPaymentService)
    {
        var buyerId = UserIdentity.GetUserName(_httpContextAccessor.HttpContext);
        var orders = await orderPaymentService.GetMyOrdersAsync(buyerId, default);
        var orderIds = orders.Select(o => o.Id).ToList();
        var refunds = await orderPaymentService.GetRefundsAsync(orderIds, default);
        var refundsByOrder = refunds.GroupBy(r => r.OrderId).ToDictionary(g => g.Key, g => g.ToList());

        response.Orders = orders.Select(order => new OrderSummaryDto
        {
            OrderId = order.Id,
            OrderDate = order.OrderDate,
            Total = order.Total(),
            Currency = order.PaymentCurrency ?? string.Empty,
            PaymentStatus = order.PaymentStatus.ToString(),
            FulfilmentStatus = order.FulfilmentStatus.ToString(),
            PayPalOrderId = order.PayPalOrderId,
            AuthorizationId = order.PayPalAuthorizationId,
            AuthorizationStatus = order.AuthorizationStatus,
            AuthorizationExpiresAt = order.AuthorizationExpiresAt,
            AuthorizedAt = order.AuthorizedAt,
            CaptureId = order.PayPalCaptureId,
            CaptureStatus = order.CaptureStatus,
            CapturedAmount = order.CapturedAmount,
            PayPalFee = order.PayPalFee,
            NetAmount = order.NetAmount,
            RefundedAmount = order.RefundedAmount,
            RemainingRefundableAmount = order.CapturedAmount.HasValue ? order.RemainingRefundableAmount() : null,
            FulfilledAt = order.FulfilledAt,
            CancelledAt = order.CancelledAt,
            Refunds = refundsByOrder.TryGetValue(order.Id, out var orderRefunds)
                ? orderRefunds.Select(r => new RefundDto
                {
                    RefundId = r.PayPalRefundId,
                    Amount = r.Amount,
                    Currency = r.Currency,
                    Status = r.Status,
                    IdempotencyKey = r.IdempotencyKey,
                    Note = r.Note,
                    CreatedAt = r.CreatedAt
                }).ToList()
                : new List<RefundDto>(),
            Items = order.OrderItems.Select(oi => new OrderItemDto
            {
                CatalogItemId = oi.ItemOrdered.CatalogItemId,
                ProductName = oi.ItemOrdered.ProductName,
                UnitPrice = oi.UnitPrice,
                Units = oi.Units,
                LineTotal = oi.UnitPrice * oi.Units
            }).ToList()
        }).ToList();

        return Results.Ok(response);
    }
}
