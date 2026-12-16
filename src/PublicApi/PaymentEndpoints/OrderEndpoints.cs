using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpRequest http, ClaimsPrincipal user, IOrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var body = await PaymentRequestParser.ReadJsonBodyAsync(http, cancellationToken);
                var parsed = PaymentRequestParser.ParsePlaceOrder(body);
                var buyerId = PaymentRequestParser.GetUserName(user);
                var result = await service.PlaceOrderAsync(buyerId, parsed.Items, parsed.ShippingAddress, cancellationToken);
                var response = new PlaceOrderResponse
                {
                    OrderId = result.OrderId,
                    OrderDate = result.OrderDate,
                    Total = result.Total,
                    Currency = result.Currency,
                    Status = result.Status,
                    PaymentStatus = result.PaymentStatus,
                    FulfilmentStatus = result.FulfilmentStatus,
                    Items = result.Items
                };
                return Results.Created($"api/orders/{result.OrderId}", response);
            })
            .Produces<PlaceOrderResponse>(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }
}

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpRequest http, ClaimsPrincipal user, IOrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var body = await PaymentRequestParser.ReadJsonBodyAsync(http, cancellationToken);
                var parsed = PaymentRequestParser.ParsePayOrder(body);
                var buyerId = PaymentRequestParser.GetUserName(user);
                var result = await service.PayOrderAsync(buyerId, orderId, parsed.Card, parsed.PaymentMethodId, cancellationToken);
                var response = new PayOrderResponse
                {
                    OrderId = result.OrderId,
                    Status = result.Status,
                    PaymentStatus = result.PaymentStatus,
                    PayPalOrderId = result.PayPalOrderId,
                    AuthorizationId = result.AuthorizationId,
                    AuthorizationStatus = result.AuthorizationStatus,
                    AuthorizationExpiresAt = result.AuthorizationExpiresAt,
                    Amount = result.Amount,
                    AuthorizedAmount = result.AuthorizedAmount,
                    AmountHeld = result.AuthorizedAmount,
                    Currency = result.Currency,
                    CardBrand = result.CardBrand,
                    CardLast4 = result.CardLast4,
                    IdempotentReplay = result.IdempotentReplay
                };
                return Results.Ok(response);
            })
            .Produces<PayOrderResponse>()
            .WithTags("OrderEndpoints");
    }
}

public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, IOrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var result = await service.FulfilOrderAsync(orderId, cancellationToken);
                var response = new FulfilOrderResponse
                {
                    OrderId = result.OrderId,
                    Status = result.Status,
                    PaymentStatus = result.PaymentStatus,
                    FulfilmentStatus = result.FulfilmentStatus,
                    AuthorizationId = result.AuthorizationId,
                    AuthorizationStatus = result.AuthorizationStatus,
                    CaptureId = result.CaptureId,
                    CaptureStatus = result.CaptureStatus,
                    CapturedAmount = result.CapturedAmount,
                    PayPalFee = result.PayPalFee,
                    Fee = result.PayPalFee,
                    NetAmount = result.NetAmount,
                    NetProceeds = result.NetAmount,
                    RefundedAmount = result.RefundedAmount,
                    Currency = result.Currency,
                    WasReauthorized = result.WasReauthorized,
                    Reauthorized = result.WasReauthorized,
                    IdempotentReplay = result.IdempotentReplay
                };
                return Results.Ok(response);
            })
            .Produces<FulfilOrderResponse>()
            .WithTags("OrderEndpoints");
    }
}

public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, IOrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var result = await service.CancelOrderAsync(orderId, cancellationToken);
                var response = new CancelOrderResponse
                {
                    OrderId = result.OrderId,
                    Status = result.Status,
                    PaymentStatus = result.PaymentStatus,
                    FulfilmentStatus = result.FulfilmentStatus,
                    AuthorizationId = result.AuthorizationId,
                    AuthorizationStatus = result.AuthorizationStatus,
                    Released = result.Released,
                    IdempotentReplay = result.IdempotentReplay
                };
                return Results.Ok(response);
            })
            .Produces<CancelOrderResponse>()
            .WithTags("OrderEndpoints");
    }
}

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, HttpRequest http, ClaimsPrincipal user, IOrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var body = await PaymentRequestParser.ReadJsonBodyAsync(http, cancellationToken);
                var parsed = PaymentRequestParser.ParseRefund(body, http);
                var buyerId = PaymentRequestParser.GetUserName(user);
                var result = await service.RefundOrderAsync(buyerId, orderId, parsed.Amount, parsed.IdempotencyKey ?? string.Empty, parsed.Reason, cancellationToken);
                var response = new RefundOrderResponse
                {
                    OrderId = result.OrderId,
                    RefundId = result.RefundId,
                    Status = result.Status,
                    Amount = result.Amount,
                    Currency = result.Currency,
                    TotalRefunded = result.TotalRefunded,
                    RemainingRefundable = result.RemainingRefundable,
                    PaymentStatus = result.PaymentStatus,
                    IdempotentReplay = result.IdempotentReplay
                };
                return Results.Ok(response);
            })
            .Produces<RefundOrderResponse>()
            .WithTags("OrderEndpoints");
    }
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IOrderPaymentService service, CancellationToken cancellationToken) =>
            {
                var buyerId = PaymentRequestParser.GetUserName(user);
                var orders = await service.GetMyOrdersAsync(buyerId, cancellationToken);
                var response = new MyOrdersResponse
                {
                    Orders = orders.ToList(),
                    Count = orders.Count
                };
                return Results.Ok(response);
            })
            .Produces<MyOrdersResponse>()
            .WithTags("OrderEndpoints");
    }
}
