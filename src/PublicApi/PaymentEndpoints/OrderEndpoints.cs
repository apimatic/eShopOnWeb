using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.PaymentEndpoints.PaymentEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PlaceOrderItemDto { public int CatalogItemId { get; set; } public int Quantity { get; set; } }
public class ShipToDto { public string? Street { get; set; } public string? City { get; set; } public string? State { get; set; } public string? Country { get; set; } public string? ZipCode { get; set; } }
public class PlaceOrderRequest { public List<PlaceOrderItemDto>? Items { get; set; } public ShipToDto? ShipToAddress { get; set; } }

public class PayOrderRequest
{
    public CardDto? Card { get; set; }
    public string? PaymentMethodId { get; set; }
    // flat card fields are accepted too
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }
}

public class RefundOrderRequest { public decimal? Amount { get; set; } public string? IdempotencyKey { get; set; } }

/// <summary>Places an order (awaiting payment) from catalog item ids and quantities</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = Scheme)] async (PlaceOrderRequest request, ClaimsPrincipal user, OrderPlacementService svc, PaymentService payments) =>
            {
                var buyer = Caller(user);
                var items = request.Items?.ConvertAll(i => new PlaceOrderItem(i.CatalogItemId, i.Quantity));
                var shipTo = request.ShipToAddress is null ? null : new ShipToInput(request.ShipToAddress.Street, request.ShipToAddress.City, request.ShipToAddress.State, request.ShipToAddress.Country, request.ShipToAddress.ZipCode);
                var id = await svc.PlaceAsync(buyer, items, shipTo);
                var view = await payments.GetOrderAsync(buyer, id);
                return Results.Created($"api/my-orders", view);
            })
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags(Tag);
    }
}

/// <summary>Authorizes (holds) the order total on a card or saved card; nothing is captured yet</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = Scheme)] async (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService svc) =>
            {
                var card = ToCard(request.Card) ?? (request.Number is null && request.Expiry is null && request.SecurityCode is null ? null
                    : ToCard(new CardDto { Name = request.Name, Number = request.Number, Expiry = request.Expiry, SecurityCode = request.SecurityCode, BillingAddress = request.BillingAddress }));
                if (card is not null && card.BillingAddress is null && request.BillingAddress is not null)
                    card = card with { BillingAddress = ToCard(new CardDto { BillingAddress = request.BillingAddress })!.BillingAddress };
                return Results.Ok(await svc.PayAsync(Caller(user), orderId, new PayCommand(card, request.PaymentMethodId)));
            })
            .Produces<OrderView>()
            .WithTags(Tag);
    }
}

/// <summary>Operator: marks the order fulfilled, which captures the held funds</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = AdminRole, AuthenticationSchemes = Scheme)] async (int orderId, PaymentService svc) =>
                Results.Ok(await svc.FulfilAsync(orderId)))
            .Produces<OrderView>()
            .WithTags(Tag);
    }
}

/// <summary>Operator: cancels before fulfilment and releases the held funds</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = AdminRole, AuthenticationSchemes = Scheme)] async (int orderId, PaymentService svc) =>
                Results.Ok(await svc.CancelAsync(orderId)))
            .Produces<OrderView>()
            .WithTags(Tag);
    }
}

/// <summary>Refunds a fulfilled order, in full or in part, under a caller supplied idempotency key</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = Scheme)] async (int orderId, RefundOrderRequest? request, HttpRequest http, ClaimsPrincipal user, PaymentService svc) =>
            {
                string? key = request?.IdempotencyKey;
                if (string.IsNullOrWhiteSpace(key)) key = http.Headers["Idempotency-Key"].ToString();
                if (string.IsNullOrWhiteSpace(key)) key = http.Headers["X-Idempotency-Key"].ToString();
                var result = await svc.RefundAsync(Caller(user), orderId, request?.Amount, key);
                return result.Replayed ? Results.Ok(result) : Results.Created($"api/my-orders", result);
            })
            .Produces<RefundResult>(StatusCodes.Status201Created)
            .WithTags(Tag);
    }
}

/// <summary>The caller's orders with their payment state</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = Scheme)] async (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Results.Ok(await svc.MyOrdersAsync(Caller(user), ct)))
            .Produces<IReadOnlyList<OrderView>>()
            .WithTags(Tag);
    }
}

/// <summary>Operator: PayPal's own transaction record for a date range against eShop's orders</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = AdminRole, AuthenticationSchemes = Scheme)] async (string? from, string? to, ReconciliationService svc, CancellationToken ct) =>
                Results.Ok(await svc.ReportAsync(ParseDate(from, "from"), ParseDate(to, "to"), ct)))
            .Produces<ReconciliationReport>()
            .WithTags(Tag);
    }
}

public class SavePaymentMethodRequest
{
    public string? Name { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? SecurityCode { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }
    public CardDto? Card { get; set; }
}

/// <summary>Saves a card (vaulted at PayPal) for the signed-in shopper</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = Scheme)] async (SavePaymentMethodRequest request, ClaimsPrincipal user, SavedCardService svc) =>
            {
                var card = ToCard(request.Card) ?? ToCard(new CardDto { Name = request.Name, Number = request.Number, Expiry = request.Expiry, SecurityCode = request.SecurityCode, BillingAddress = request.BillingAddress });
                return Results.Created("api/payment-methods", await svc.SaveAsync(Caller(user), card!));
            })
            .Produces<PaymentMethodView>(StatusCodes.Status201Created)
            .WithTags(Tag);
    }
}

/// <summary>The caller's saved cards</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = Scheme)] async (ClaimsPrincipal user, SavedCardService svc, CancellationToken ct) =>
                Results.Ok((await svc.ListAsync(Caller(user), ct)).PaymentMethods))
            .Produces<IReadOnlyList<PaymentMethodView>>()
            .WithTags(Tag);
    }
}

/// <summary>Removes one of the caller's saved cards</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = Scheme)] async (string paymentMethodId, ClaimsPrincipal user, SavedCardService svc) =>
            {
                await svc.DeleteAsync(Caller(user), paymentMethodId);
                return Results.NoContent();
            })
            .WithTags(Tag);
    }
}
