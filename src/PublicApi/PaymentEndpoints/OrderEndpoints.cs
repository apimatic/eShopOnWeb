using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class Caller
{
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    /// <summary>The caller's identity always comes from the token, never from the request.</summary>
    public static string BuyerId(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } name ? name
        : throw new PaymentApiException(401, "unauthenticated", "The token carries no user name.");
}

// ---------------------------------------------------------------------------------------------- POST /api/orders

public class CreateOrderBody
{
    public List<OrderLineRequest>? Items { get; set; }
    public ShipToAddressRequest? ShipToAddress { get; set; }
}

public record CreateOrderRequest(string BuyerId, CreateOrderBody Body, CancellationToken Ct);

/// <summary>Places an order from catalog items; it starts awaiting payment.</summary>
public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (CreateOrderBody body, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
                await HandleAsync(new CreateOrderRequest(Caller.BuyerId(user), body, ct), service))
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, PaymentService service)
    {
        var order = await service.CreateOrderAsync(request.BuyerId, request.Body.Items, request.Body.ShipToAddress, request.Ct);
        // orderId is a top-level field of the response body.
        return Results.Created($"api/my-orders", new { orderId = order.OrderId, status = order.Status, total = order.Total, currency = order.Currency, order });
    }
}

// ---------------------------------------------------------------------------------------------- POST /api/orders/{id}/pay

public class PayOrderBody
{
    /// <summary>One-off card. Never stored.</summary>
    public CardRequestModel? Card { get; set; }
    /// <summary>Or the id of one of the caller's saved cards.</summary>
    public string? PaymentMethodId { get; set; }
}

public record PayOrderRequest(string BuyerId, int OrderId, PayOrderBody Body, CancellationToken Ct);

/// <summary>Authorizes (holds, does not take) the order total.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int orderId, PayOrderBody body, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
                await HandleAsync(new PayOrderRequest(Caller.BuyerId(user), orderId, body, ct), service))
            .Produces<OrderView>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, PaymentService service) =>
        Results.Ok(await service.PayAsync(request.BuyerId, request.OrderId, request.Body.Card, request.Body.PaymentMethodId, request.Ct));
}

// ---------------------------------------------------------------------------------------------- POST /api/orders/{id}/fulfil

public record OrderActionRequest(int OrderId, CancellationToken Ct);

/// <summary>Operator: marks the order fulfilled; this is when the money is captured.</summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Jwt)] async (int orderId, PaymentService service, CancellationToken ct) =>
                await HandleAsync(new OrderActionRequest(orderId, ct), service))
            .Produces<OrderView>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, PaymentService service) =>
        Results.Ok(await service.FulfilAsync(request.OrderId, request.Ct));
}

// ---------------------------------------------------------------------------------------------- POST /api/orders/{id}/cancel

/// <summary>Operator: cancels before fulfilment; the shopper's held funds are released.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Jwt)] async (int orderId, PaymentService service, CancellationToken ct) =>
                await HandleAsync(new OrderActionRequest(orderId, ct), service))
            .Produces<OrderView>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, PaymentService service) =>
        Results.Ok(await service.CancelAsync(request.OrderId, request.Ct));
}

// ---------------------------------------------------------------------------------------------- POST /api/orders/{id}/refunds

public class RefundOrderBody
{
    /// <summary>Required. Repeating a request under the same key never refunds twice.</summary>
    public string? IdempotencyKey { get; set; }
    /// <summary>Omit to refund everything still refundable.</summary>
    public decimal? Amount { get; set; }
}

public record RefundOrderRequest(string BuyerId, int OrderId, RefundOrderBody Body, CancellationToken Ct);

/// <summary>Refunds the captured payment of a fulfilled order, in full or in part.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (int orderId, RefundOrderBody body, ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
                await HandleAsync(new RefundOrderRequest(Caller.BuyerId(user), orderId, body, ct), service))
            .Produces<RefundResultView>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService service)
    {
        var r = await service.RefundAsync(request.BuyerId, request.OrderId, request.Body.IdempotencyKey, request.Body.Amount, request.Ct);
        // refundId is a top-level field of the response body.
        return Results.Ok(new { refundId = r.RefundId, status = r.Status, amount = r.Amount, order = r.Order });
    }
}

// ---------------------------------------------------------------------------------------------- GET /api/my-orders

public record MyOrdersRequest(string BuyerId, CancellationToken Ct);

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, MyOrdersRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Caller.Jwt)] async (ClaimsPrincipal user, PaymentService service, CancellationToken ct) =>
                await HandleAsync(new MyOrdersRequest(Caller.BuyerId(user), ct), service))
            .Produces<IReadOnlyList<OrderView>>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(MyOrdersRequest request, PaymentService service) =>
        Results.Ok(new { orders = await service.MyOrdersAsync(request.BuyerId, request.Ct) });
}

// ---------------------------------------------------------------------------------------------- GET /api/reconciliation

public record ReconciliationRequest(string? From, string? To, CancellationToken Ct);

/// <summary>Operator: PayPal's own transaction record for a date range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, ReconciliationService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Jwt)] async (string? from, string? to, ReconciliationService service, CancellationToken ct) =>
                await HandleAsync(new ReconciliationRequest(from, to, ct), service))
            .Produces<ReconciliationReport>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, ReconciliationService service)
    {
        var from = ParseTime(request.From, "from");
        var to = ParseTime(request.To, "to");
        return Results.Ok(await service.ReportAsync(from, to, request.Ct));
    }

    private static DateTimeOffset ParseTime(string? value, string name) =>
        DateTimeOffset.TryParse(value?.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? t : throw PaymentApiException.Invalid($"'{name}' must be an ISO-8601 date-time, e.g. 2026-01-31T00:00:00Z.");
}
