using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class Caller
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public static string Id(ClaimsPrincipal user) => user.Identity?.Name ?? throw new PaymentRuleException(401, "Unauthenticated.");
}

// ---------------------------------------------------------------------------- POST /api/orders

public class PlaceOrderRequestBody
{
    public List<PlaceOrderLine>? Items { get; set; }
    public PlaceOrderAddress? ShipToAddress { get; set; }
}
public class PlaceOrderLine { public int CatalogItemId { get; set; } public int Quantity { get; set; } }
public class PlaceOrderAddress
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}
public class PlaceOrderRequest : BaseRequest
{
    public string BuyerId { get; init; } = "";
    public PlaceOrderRequestBody Body { get; init; } = new();
}

/// <summary>Places an order from catalog items; it starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint<IResult, PlaceOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (PlaceOrderRequestBody body, ClaimsPrincipal user, PaymentService svc) =>
                await HandleAsync(new PlaceOrderRequest { BuyerId = Caller.Id(user), Body = body }, svc))
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PlaceOrderRequest request, PaymentService svc)
    {
        return await PaymentResults.RunAsync(async () =>
        {
            var a = request.Body.ShipToAddress;
            var addr = a is null ? null : new Address(a.Street ?? "N/A", a.City ?? "N/A", a.State ?? "N/A", a.Country ?? "N/A", a.ZipCode ?? "N/A");
            var order = await svc.PlaceOrderAsync(request.BuyerId,
                (request.Body.Items ?? new()).Select(i => new OrderLineInput(i.CatalogItemId, i.Quantity)).ToList(), addr, default);
            var view = PaymentService.ToView(order, null);
            return Results.Created($"api/my-orders", view);
        }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    }
}

// ---------------------------------------------------------------------------- GET /api/my-orders

public class MyOrdersRequest : BaseRequest { public string BuyerId { get; init; } = ""; }

public class MyOrdersEndpoint : IEndpoint<IResult, MyOrdersRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (ClaimsPrincipal user, PaymentService svc) =>
                await HandleAsync(new MyOrdersRequest { BuyerId = Caller.Id(user) }, svc))
            .Produces<List<OrderView>>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(MyOrdersRequest request, PaymentService svc) =>
        await PaymentResults.RunAsync(async () => Results.Ok(await svc.MyOrdersAsync(request.BuyerId, default)),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
}

// ---------------------------------------------------------------------------- POST /api/orders/{id}/pay

public class PayCardBody
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    /// <summary>YYYY-MM</summary>
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public PayBillingAddress? BillingAddress { get; set; }
}
public class PayBillingAddress
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }

    public BillingAddressInput ToInput() => new(AddressLine1, AddressLine2, City, State, PostalCode, CountryCode ?? "");
}
public class PayOrderRequestBody
{
    /// <summary>Card details for a one-off payment (omit when paying with a saved card).</summary>
    public PayCardBody? Card { get; set; }
    /// <summary>Id of one of the caller's saved cards (omit when sending card details).</summary>
    public string? PaymentMethodId { get; set; }

    public CardInput? ToCard() => Card is null ? null
        : new CardInput(Card.Name ?? "", Card.Number ?? "", Card.Expiry ?? "", Card.SecurityCode, Card.BillingAddress?.ToInput());
}
public class PayOrderRequest : BaseRequest
{
    public int OrderId { get; init; }
    public string BuyerId { get; init; } = "";
    public PayOrderRequestBody Body { get; init; } = new();
}

/// <summary>Authorizes (holds) the order total on a card; nothing is taken until fulfilment.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int orderId, PayOrderRequestBody body, ClaimsPrincipal user, PaymentService svc) =>
                await HandleAsync(new PayOrderRequest { OrderId = orderId, BuyerId = Caller.Id(user), Body = body }, svc))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, PaymentService svc) =>
        await PaymentResults.RunAsync(async () =>
            Results.Ok(await svc.PayAsync(request.BuyerId, request.OrderId, new PayInput(request.Body.ToCard(), request.Body.PaymentMethodId), default)),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
}

// ---------------------------------------------------------------------------- operator: fulfil / cancel

public class OrderActionRequest : BaseRequest { public int OrderId { get; init; } }

/// <summary>Operator: marks the order fulfilled and captures the held funds.</summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Scheme)] async (int orderId, PaymentService svc) =>
                await HandleAsync(new OrderActionRequest { OrderId = orderId }, svc))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, PaymentService svc) =>
        await PaymentResults.RunAsync(async () => Results.Ok(await svc.FulfilAsync(request.OrderId, default)),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
}

/// <summary>Operator: cancels an order before fulfilment and releases the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Scheme)] async (int orderId, PaymentService svc) =>
                await HandleAsync(new OrderActionRequest { OrderId = orderId }, svc))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, PaymentService svc) =>
        await PaymentResults.RunAsync(async () => Results.Ok(await svc.CancelAsync(request.OrderId, default)),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
}

// ---------------------------------------------------------------------------- POST /api/orders/{id}/refunds

public class RefundRequestBody
{
    /// <summary>Amount to refund; omit to refund everything still refundable.</summary>
    public decimal? Amount { get; set; }
    /// <summary>Caller-supplied key; repeating a request under the same key never refunds twice.</summary>
    public string? IdempotencyKey { get; set; }
}
public class RefundOrderRequest : BaseRequest
{
    public int OrderId { get; init; }
    public string BuyerId { get; init; } = "";
    public RefundRequestBody Body { get; init; } = new();
}

public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = Caller.Scheme)] async (int orderId, RefundRequestBody body, ClaimsPrincipal user, PaymentService svc) =>
                await HandleAsync(new RefundOrderRequest { OrderId = orderId, BuyerId = Caller.Id(user), Body = body }, svc))
            .Produces<RefundResult>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService svc) =>
        await PaymentResults.RunAsync(async () =>
            Results.Ok(await svc.RefundAsync(request.BuyerId, request.OrderId, request.Body.Amount, request.Body.IdempotencyKey ?? "", default)),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
}

// ---------------------------------------------------------------------------- GET /api/reconciliation

public class ReconciliationRequest : BaseRequest
{
    public DateTimeOffset From { get; init; }
    public DateTimeOffset To { get; init; }
}

/// <summary>Operator: PayPal's own transaction record for a range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, ReconciliationService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Caller.Admins, AuthenticationSchemes = Caller.Scheme)] async (DateTimeOffset from, DateTimeOffset to, ReconciliationService svc, HttpContext http) =>
                await HandleAsync(new ReconciliationRequest { From = from, To = to }, svc))
            .Produces<ReconciliationReport>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, ReconciliationService svc) =>
        await PaymentResults.RunAsync(async () => Results.Ok(await svc.RunAsync(request.From, request.To, default)),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
}
