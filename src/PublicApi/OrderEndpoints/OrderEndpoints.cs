using System;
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
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using Admin = BlazorShared.Authorization.Constants.Roles;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class OrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int Quantity { get; set; } = 1;
}

public class ShipToAddressRequest
{
    public string Street { get; set; } = "";
    public string City { get; set; } = "";
    public string? State { get; set; }
    public string Country { get; set; } = "";
    public string ZipCode { get; set; } = "";
}

public class PlaceOrderRequest
{
    public List<OrderItemRequest> Items { get; set; } = new();
    public ShipToAddressRequest? ShipToAddress { get; set; }
}

public class PayOrderRequest
{
    /// <summary>One-off card payment. Mutually exclusive with <see cref="PaymentMethodId"/>.</summary>
    public CardDto? Card { get; set; }
    /// <summary>One of the caller's saved cards.</summary>
    public string? PaymentMethodId { get; set; }
}

public class RefundOrderRequest
{
    /// <summary>Omit for a refund of everything still refundable.</summary>
    public decimal? Amount { get; set; }
    /// <summary>Caller-supplied idempotency key; the Idempotency-Key header is accepted as well.</summary>
    public string? IdempotencyKey { get; set; }
    public string? Reason { get; set; }
}

/// <summary>Places an order from catalog items; it starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
            {
                var s = request.ShipToAddress;
                var address = s is null ? null : new Address(s.Street, s.City, s.State ?? "", s.Country, s.ZipCode);
                var (order, payment) = await payments.PlaceOrderAsync(user.UserName(),
                    (request.Items ?? new()).Select(i => new OrderLine(i.CatalogItemId, i.Quantity)).ToList(), address, ct);
                return Results.Created($"api/my-orders", PaymentViews.OrderView(order, payment));
            })
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Authorizes (holds) the order total, by one-off card or saved card.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
            {
                var card = request.Card?.ToInput();
                var p = await payments.PayAsync(user.UserName(), orderId, card, string.IsNullOrWhiteSpace(request.PaymentMethodId) ? null : request.PaymentMethodId, ct);
                return Results.Ok(new { orderId, state = p.State, payment = PaymentViews.Payment(p) });
            })
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: marks an order fulfilled, which captures the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = Admin.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService payments, CancellationToken ct) =>
            {
                var p = await payments.FulfilAsync(orderId, ct);
                return Results.Ok(new { orderId, state = p.State, payment = PaymentViews.Payment(p) });
            })
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: cancels before fulfilment, releasing the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = Admin.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService payments, CancellationToken ct) =>
            {
                var p = await payments.CancelAsync(orderId, ct);
                return Results.Ok(new { orderId, state = p.State, payment = PaymentViews.Payment(p) });
            })
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Refunds a fulfilled order in full or in part.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, HttpRequest http, ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
            {
                var key = request.IdempotencyKey ?? http.Headers["Idempotency-Key"].FirstOrDefault() ?? "";
                var (refund, p) = await payments.RefundAsync(user.UserName(), orderId, request.Amount, key, request.Reason, ct);
                return Results.Ok(PaymentViews.Refund(refund, p));
            })
            .WithTags("OrderEndpoints");
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
            {
                var list = await payments.MyOrdersAsync(user.UserName(), ct);
                return Results.Ok(new { orders = list.Select(x => PaymentViews.OrderView(x.order, x.payment)) });
            })
            .WithTags("OrderEndpoints");
    }
}
