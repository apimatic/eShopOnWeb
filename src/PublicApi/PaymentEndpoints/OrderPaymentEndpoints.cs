using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Shared request shape: who is calling, the body, and the request's cancellation token.</summary>
public class PaymentRequest<TBody> : BaseRequest
{
    public string Caller { get; init; } = string.Empty;
    public int OrderId { get; init; }
    public TBody? Body { get; init; }
    public CancellationToken Cancellation { get; init; }
}

public static class CallerExtensions
{
    /// <summary>The shopper identity from the JWT (the token's Name claim, which is also Order.BuyerId).</summary>
    public static string BuyerId(this ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
        ?? throw new PaymentException(401, "The token carries no user name.");
}

internal static class Auth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
}

/// <summary>Places an order from catalog items; prices come from the catalog. The order starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint<IResult, PaymentRequest<PlaceOrderInput>, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (PlaceOrderInput body, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new PaymentRequest<PlaceOrderInput> { Caller = user.BuyerId(), Body = body, Cancellation = ct }, svc))
            .Produces<PlaceOrderResult>(StatusCodes.Status201Created)
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentRequest<PlaceOrderInput> request, PaymentService svc)
    {
        var result = await svc.PlaceOrderAsync(request.Caller, request.Body ?? new PlaceOrderInput(), request.Cancellation);
        return Results.Created($"api/my-orders", result);
    }
}

/// <summary>Authorizes (holds, does not take) the order total with a one-off card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PaymentRequest<PayInput>, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int orderId, PayInput body, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new PaymentRequest<PayInput> { Caller = user.BuyerId(), OrderId = orderId, Body = body, Cancellation = ct }, svc))
            .Produces<PaymentView>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentRequest<PayInput> request, PaymentService svc) =>
        Results.Ok(await svc.PayAsync(request.Caller, request.OrderId, request.Body ?? new PayInput(), request.Cancellation));
}

/// <summary>Operator: marks the order fulfilled, which captures the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, PaymentRequest<object>, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = Auth.Admins, AuthenticationSchemes = Auth.Scheme)] async (int orderId, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new PaymentRequest<object> { OrderId = orderId, Cancellation = ct }, svc))
            .Produces<PaymentView>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentRequest<object> request, PaymentService svc) =>
        Results.Ok(await svc.FulfilAsync(request.OrderId, request.Cancellation));
}

/// <summary>Operator: cancels before fulfilment, releasing the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, PaymentRequest<object>, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = Auth.Admins, AuthenticationSchemes = Auth.Scheme)] async (int orderId, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new PaymentRequest<object> { OrderId = orderId, Cancellation = ct }, svc))
            .Produces<PaymentView>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentRequest<object> request, PaymentService svc) =>
        Results.Ok(await svc.CancelAsync(request.OrderId, request.Cancellation));
}

/// <summary>Refunds (fully or partly) the captured payment of the caller's own order.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, PaymentRequest<RefundInput>, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (int orderId, RefundInput? body, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKeyHeader,
                ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                var input = new RefundInput { Amount = body?.Amount, IdempotencyKey = body?.IdempotencyKey ?? idempotencyKeyHeader };
                return await HandleAsync(new PaymentRequest<RefundInput> { Caller = user.BuyerId(), OrderId = orderId, Body = input, Cancellation = ct }, svc);
            })
            .Produces<RefundResult>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentRequest<RefundInput> request, PaymentService svc) =>
        Results.Ok(await svc.RefundAsync(request.Caller, request.OrderId, request.Body!, request.Cancellation));
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, PaymentRequest<object>, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Auth.Scheme)] async (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new PaymentRequest<object> { Caller = user.BuyerId(), Cancellation = ct }, svc))
            .Produces<System.Collections.Generic.List<MyOrderView>>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentRequest<object> request, PaymentService svc) =>
        Results.Ok(await svc.MyOrdersAsync(request.Caller, request.Cancellation));
}

public class ReconciliationRequest : BaseRequest
{
    public DateTimeOffset From { get; init; }
    public DateTimeOffset To { get; init; }
    public CancellationToken Cancellation { get; init; }
}

/// <summary>Operator: PayPal's own transaction record for a date range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Auth.Admins, AuthenticationSchemes = Auth.Scheme)] async (DateTimeOffset from, DateTimeOffset to, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new ReconciliationRequest { From = from, To = to, Cancellation = ct }, svc))
            .Produces<ReconciliationReport>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, PaymentService svc) =>
        Results.Ok(await svc.ReconcileAsync(request.From, request.To, request.Cancellation));
}
