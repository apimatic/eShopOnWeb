using System.Collections.Generic;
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

public record OrderLineBody(int CatalogItemId, int Quantity);
public record ShipToBody(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record CreateOrderBody(List<OrderLineBody>? Items, ShipToBody? ShipTo);
public record CreateOrderCall(string Buyer, CreateOrderBody Body);

/// <summary>POST /api/orders - places an order (awaiting payment) from catalog item ids and quantities.</summary>
public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderCall, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderBody body, ClaimsPrincipal user, OrderPaymentService service) =>
                await HandleAsync(new CreateOrderCall(PaymentEndpointSupport.Buyer(user), body), service))
            .Produces(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderCall call, OrderPaymentService service)
    {
        var lines = (call.Body.Items ?? new()).Select(i => new OrderLineInput(i.CatalogItemId, i.Quantity)).ToList();
        var ship = call.Body.ShipTo is null ? null : new ShipToInput(call.Body.ShipTo.Street, call.Body.ShipTo.City, call.Body.ShipTo.State, call.Body.ShipTo.Country, call.Body.ShipTo.ZipCode);
        var orderId = await service.CreateOrderAsync(call.Buyer, lines, ship, CancellationToken.None);
        return Results.Created($"api/my-orders", new { orderId, status = "AwaitingPayment" });
    }
}

public record PayOrderBody(CardBody? Card, int? SavedPaymentMethodId);
public record PayOrderCall(string Buyer, int OrderId, PayOrderBody Body);

/// <summary>POST /api/orders/{orderId}/pay - authorizes (holds) the order total with a one-off card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderCall, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderBody body, ClaimsPrincipal user, OrderPaymentService service) =>
                await HandleAsync(new PayOrderCall(PaymentEndpointSupport.Buyer(user), orderId, body), service))
            .Produces<PaymentView>()
            .WithTags("PaymentEndpoints");
    }

    // Writes deliberately ignore the caller's abort token: a hang-up must not cut a write PayPal may be carrying out.
    public async Task<IResult> HandleAsync(PayOrderCall call, OrderPaymentService service) =>
        Results.Ok(await service.PayAsync(call.OrderId, call.Buyer, call.Body.Card?.ToInput(), call.Body.SavedPaymentMethodId, CancellationToken.None));
}

/// <summary>POST /api/orders/{orderId}/fulfil - operator: captures the held funds.</summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, int, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service) => await HandleAsync(orderId, service))
            .Produces<PaymentView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, OrderPaymentService service) =>
        Results.Ok(await service.FulfilAsync(orderId, CancellationToken.None));
}

/// <summary>POST /api/orders/{orderId}/cancel - operator: releases the hold before fulfilment.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, int, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service) => await HandleAsync(orderId, service))
            .Produces<PaymentView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, OrderPaymentService service) =>
        Results.Ok(await service.CancelAsync(orderId, CancellationToken.None));
}

public record RefundBody(decimal? Amount, string? IdempotencyKey);
public record RefundCall(string Buyer, int OrderId, RefundBody Body);

/// <summary>POST /api/orders/{orderId}/refunds - refunds (part of) the captured payment; idempotent per idempotencyKey.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundCall, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundBody body, ClaimsPrincipal user, OrderPaymentService service) =>
                await HandleAsync(new RefundCall(PaymentEndpointSupport.Buyer(user), orderId, body), service))
            .Produces(StatusCodes.Status200OK)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundCall call, OrderPaymentService service)
    {
        var (payment, refund) = await service.RefundAsync(call.OrderId, call.Buyer, call.Body.Amount, call.Body.IdempotencyKey ?? "", CancellationToken.None);
        return Results.Ok(new
        {
            refundId = refund.RefundId,
            refund.IdempotencyKey,
            refund.Amount,
            refund.Status,
            orderStatus = payment.Status,
            payment.RefundedAmount,
            payment.CapturedAmount,
        });
    }
}

/// <summary>GET /api/my-orders - the caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, string, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
                await HandleAsync(PaymentEndpointSupport.Buyer(user), service, ct))
            .Produces<IReadOnlyList<PaymentView>>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(string buyer, OrderPaymentService service) => HandleAsync(buyer, service, CancellationToken.None);

    private async Task<IResult> HandleAsync(string buyer, OrderPaymentService service, CancellationToken ct) =>
        Results.Ok(new { orders = await service.MyOrdersAsync(buyer, ct) });
}
