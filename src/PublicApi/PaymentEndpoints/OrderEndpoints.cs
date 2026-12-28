using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class OrderLineRequest { public int CatalogItemId { get; set; } public int Quantity { get; set; } }
public class AddressRequest { public string? Street { get; set; } public string? City { get; set; } public string? State { get; set; } public string? Country { get; set; } public string? ZipCode { get; set; } }
public class PlaceOrderRequest : BaseRequest { public List<OrderLineRequest>? Items { get; set; } public AddressRequest? ShipToAddress { get; set; } }

public class CardRequestDto
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public CardInput ToCard() => CardParsing.Parse(Name, Number, Expiry, SecurityCode);
    public override string ToString() => "CardRequestDto(***)";
}

public class PayOrderRequest : BaseRequest { public CardRequestDto? Card { get; set; } public string? PaymentMethodId { get; set; } }
public class RefundOrderRequest : BaseRequest { public string? IdempotencyKey { get; set; } public decimal? Amount { get; set; } }

/// <summary>Places an order from catalog items; it starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders", [Authorize(AuthenticationSchemes = PaymentHttp.Scheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService svc, ILogger<PlaceOrderEndpoint> log) =>
            await PaymentHttp.Run(log, async () =>
            {
                var a = request.ShipToAddress;
                var (id, total, cur) = await svc.PlaceOrderAsync(PaymentHttp.ShopperId(user),
                    (request.Items ?? new()).Select(i => new OrderLineInput(i.CatalogItemId, i.Quantity)).ToList(),
                    a is null ? null : new AddressInput(a.Street, a.City, a.State, a.Country, a.ZipCode));
                return Results.Created($"api/my-orders", new { orderId = id, total, currency = cur, state = Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate.PaymentStates.AwaitingPayment });
            }))
            .Produces(201).WithTags("OrderEndpoints");
    }

}

/// <summary>Authorizes (holds) the order total with a one-off card or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay", [Authorize(AuthenticationSchemes = PaymentHttp.Scheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService svc, ILogger<PayOrderEndpoint> log) =>
            await PaymentHttp.Run(log, async () =>
            {
                var card = request.Card?.ToCard();
                var pay = await svc.PayAsync(orderId, PaymentHttp.ShopperId(user), card, request.PaymentMethodId);
                return Results.Ok(new { orderId, payment = pay });
            }))
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: marks the order fulfilled and captures the held funds.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil", [Authorize(Roles = PaymentHttp.Admin, AuthenticationSchemes = PaymentHttp.Scheme)] async
            (int orderId, PaymentService svc, ILogger<FulfilOrderEndpoint> log) =>
            await PaymentHttp.Run(log, async () => Results.Ok(new { orderId, payment = await svc.FulfilAsync(orderId) })))
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Operator: cancels before fulfilment, releasing the shopper's held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel", [Authorize(Roles = PaymentHttp.Admin, AuthenticationSchemes = PaymentHttp.Scheme)] async
            (int orderId, PaymentService svc, ILogger<CancelOrderEndpoint> log) =>
            await PaymentHttp.Run(log, async () => Results.Ok(new { orderId, payment = await svc.CancelAsync(orderId) })))
            .WithTags("OrderEndpoints");
    }
}

/// <summary>Refunds a fulfilled order, in full or in part, under a caller-supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds", [Authorize(AuthenticationSchemes = PaymentHttp.Scheme)] async
            (int orderId, RefundOrderRequest request, HttpRequest http, ClaimsPrincipal user, PaymentService svc, ILogger<RefundOrderEndpoint> log) =>
            await PaymentHttp.Run(log, async () =>
            {
                var key = request.IdempotencyKey ?? http.Headers["Idempotency-Key"].FirstOrDefault() ?? string.Empty;
                var r = await svc.RefundAsync(orderId, PaymentHttp.ShopperId(user), key, request.Amount);
                return Results.Ok(new { refundId = r.RefundId, status = r.Status, amount = r.Amount, totalRefunded = r.TotalRefunded, remainingRefundable = r.RemainingRefundable });
            }))
            .WithTags("OrderEndpoints");
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders", [Authorize(AuthenticationSchemes = PaymentHttp.Scheme)] async
            (ClaimsPrincipal user, PaymentService svc, ILogger<MyOrdersEndpoint> log) =>
            await PaymentHttp.Run(log, async () => Results.Ok(new { orders = await svc.MyOrdersAsync(PaymentHttp.ShopperId(user)) })))
            .WithTags("OrderEndpoints");
    }
}
