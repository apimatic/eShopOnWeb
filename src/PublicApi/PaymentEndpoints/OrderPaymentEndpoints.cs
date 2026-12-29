using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PlaceOrderRequest
{
    public List<OrderItemInput>? Items { get; set; }
    public ShipToInput? ShipToAddress { get; set; }
}

public class PayOrderRequest
{
    /// <summary>Pay with one of the caller's saved cards...</summary>
    public string? PaymentMethodId { get; set; }
    /// <summary>...or with a one-off card (never stored, never logged).</summary>
    public PayCard? Card { get; set; }
    public override string ToString() => "PayOrderRequest(redacted)";
}

public class PayCard
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public override string ToString() => "PayCard(redacted)";
}

public class RefundOrderRequest
{
    /// <summary>Omit for a full refund of what remains.</summary>
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
}

internal static class Policy
{
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
}

/// <summary>Places an order (awaiting payment) from catalog items.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, OrderPaymentService service) =>
            {
                var id = await service.PlaceOrderAsync(Caller.BuyerId(user), request.Items, request.ShipToAddress);
                return Results.Ok(await service.GetViewAsync(id) is { } view
                    ? new { orderId = id, status = view.Payment?.Status, total = view.Total, currency = view.Payment?.Currency }
                    : new { orderId = id, status = (string?)null, total = 0m, currency = (string?)null });
            })
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>Authorizes (holds) the order total on a card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, OrderPaymentService service) =>
            {
                var input = new PayInput
                {
                    PaymentMethodId = request.PaymentMethodId,
                    Card = request.Card is null ? null : new CardInput
                    {
                        Name = request.Card.Name, Number = request.Card.Number, Expiry = request.Card.Expiry, SecurityCode = request.Card.SecurityCode
                    }
                };
                return Results.Ok(await service.PayAsync(Caller.BuyerId(user), orderId, input));
            })
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>Operator: marks the order fulfilled, which captures the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = Policy.Admin, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service) => Results.Ok(await service.FulfilAsync(orderId)))
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>Operator: cancels before fulfilment and releases the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = Policy.Admin, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service) => Results.Ok(await service.CancelAsync(orderId)))
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>Refunds (fully or partly) the captured payment of the caller's own order.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, ClaimsPrincipal user, OrderPaymentService service) =>
            {
                var r = await service.RefundAsync(Caller.BuyerId(user), orderId,
                    new RefundInput { Amount = request.Amount, IdempotencyKey = request.IdempotencyKey });
                return Results.Ok(new { refundId = r.RefundId, status = r.Status, amount = r.Amount, orderPaymentStatus = r.OrderPaymentStatus });
            })
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, OrderPaymentService service) =>
                Results.Ok(new { orders = await service.MyOrdersAsync(Caller.BuyerId(user)) }))
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>Operator: PayPal's transactions for a range lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Policy.Admin, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateTimeOffset from, DateTimeOffset to, ReconciliationService service) =>
                Results.Ok(await service.RunAsync(from, to)))
            .WithTags("OrderPaymentEndpoints");
    }
}
