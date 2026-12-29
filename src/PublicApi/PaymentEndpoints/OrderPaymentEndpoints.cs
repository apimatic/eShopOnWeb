using System;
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

public record ShopperCall<T>(string BuyerId, T Body, int OrderId = 0);

/// <summary>Places an order from catalog item ids and quantities. The order starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint<IResult, ShopperCall<PlaceOrderRequest>, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService payments) =>
                await PaymentEndpointSupport.RunAsync(() => HandleAsync(new ShopperCall<PlaceOrderRequest>(PaymentEndpointSupport.BuyerId(user), request), payments)))
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ShopperCall<PlaceOrderRequest> request, PaymentService payments)
    {
        var order = await payments.PlaceOrderAsync(request.BuyerId, request.Body, CancellationToken.None);
        return Results.Created($"api/my-orders#{order.OrderId}", order);
    }
}

/// <summary>Authorizes (holds, does not take) the order total with a one-off card or one of the caller's saved cards.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, ShopperCall<PayOrderRequest>, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService payments) =>
                await PaymentEndpointSupport.RunAsync(() => HandleAsync(new ShopperCall<PayOrderRequest>(PaymentEndpointSupport.BuyerId(user), request, orderId), payments)))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ShopperCall<PayOrderRequest> request, PaymentService payments) =>
        Results.Ok(await payments.PayAsync(request.BuyerId, request.OrderId, request.Body, CancellationToken.None));
}

/// <summary>Operator: marks the order fulfilled; this is when the money is captured.</summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, int, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService payments) =>
                await PaymentEndpointSupport.RunAsync(() => HandleAsync(orderId, payments)))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, PaymentService payments) =>
        Results.Ok(await payments.FulfilAsync(orderId, CancellationToken.None));
}

/// <summary>Operator: cancels before fulfilment; the held funds are released.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, int, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService payments) =>
                await PaymentEndpointSupport.RunAsync(() => HandleAsync(orderId, payments)))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, PaymentService payments) =>
        Results.Ok(await payments.CancelAsync(orderId, CancellationToken.None));
}

/// <summary>Refunds a captured payment, in full or in part, under a caller supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, ShopperCall<RefundOrderRequest>, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, HttpRequest http, ClaimsPrincipal user, PaymentService payments) =>
            {
                // The key may also arrive as an Idempotency-Key header.
                var body = string.IsNullOrWhiteSpace(request.IdempotencyKey) && http.Headers.TryGetValue("Idempotency-Key", out var h)
                    ? request with { IdempotencyKey = h.ToString() } : request;
                return await PaymentEndpointSupport.RunAsync(() => HandleAsync(new ShopperCall<RefundOrderRequest>(PaymentEndpointSupport.BuyerId(user), body, orderId), payments));
            })
            .Produces(StatusCodes.Status200OK)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ShopperCall<RefundOrderRequest> request, PaymentService payments)
    {
        var (order, refund) = await payments.RefundAsync(request.BuyerId, request.OrderId, request.Body, CancellationToken.None);
        return Results.Ok(new
        {
            refundId = refund.RefundId,
            status = refund.Status,
            amount = refund.Amount,
            currency = order.Currency,
            idempotencyKey = refund.IdempotencyKey,
            orderId = order.OrderId,
            refundedAmount = order.Payment.RefundedAmount,
            refundableAmount = order.Payment.RefundableAmount,
            order,
        });
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, string, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService payments) =>
                await PaymentEndpointSupport.RunAsync(() => HandleAsync(PaymentEndpointSupport.BuyerId(user), payments)))
            .Produces<OrderView[]>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(string buyerId, PaymentService payments) =>
        Results.Ok(new { orders = await payments.MyOrdersAsync(buyerId, CancellationToken.None) });
}

public record ReconciliationQuery(string? From, string? To);

/// <summary>Operator: PayPal's own transaction record for a range lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationQuery, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, PaymentService payments) =>
                await PaymentEndpointSupport.RunAsync(() => HandleAsync(new ReconciliationQuery(from, to), payments)))
            .Produces<ReconciliationReport>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationQuery query, PaymentService payments)
    {
        if (!TryParse(query.From, out var from) || !TryParse(query.To, out var to))
            throw new PaymentException(400, "'from' and 'to' are required ISO-8601 date-times, e.g. 2026-01-01T00:00:00Z.", "BAD_RANGE");
        return Results.Ok(await payments.ReconcileAsync(from, to, CancellationToken.None));
    }

    // A value without an offset is taken as UTC.
    private static bool TryParse(string? s, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
}
