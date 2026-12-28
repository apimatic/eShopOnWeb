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

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

// ---- request contracts -------------------------------------------------------------------------------------

public record BillingAddressDto(string? AddressLine1, string? City, string? State, string? PostalCode, string CountryCode);
/// <summary>Card details are accepted in memory, forwarded to PayPal and never stored or logged.</summary>
public record CardDto(string Number, string Expiry, string? SecurityCode, string? Name, BillingAddressDto? BillingAddress)
{
    public CardDetails ToDetails() => new(Number, Expiry, SecurityCode, Name,
        BillingAddress is null ? null : new BillingAddressDetails(BillingAddress.AddressLine1, BillingAddress.City, BillingAddress.State, BillingAddress.PostalCode, BillingAddress.CountryCode));
}
public record OrderLineDto(int CatalogItemId, int Quantity);
public record ShipToDto(string Street, string City, string? State, string Country, string ZipCode);
public record PlaceOrderRequest(List<OrderLineDto>? Items, ShipToDto? ShipTo);
public record PayOrderRequest(CardDto? Card, string? PaymentMethodId);
public record RefundRequestDto(string IdempotencyKey, decimal? Amount);
public record RefundResponse(string RefundId, string Status, decimal Amount, string Currency, string IdempotencyKey, OrderView Order);

internal static class EndpointAuth
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    /// <summary>The caller's identity always comes from the token, never from the request.</summary>
    public static string Caller(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name)
        ?? throw new PaymentException(401, "unauthenticated", "The token carries no user name.");
}

// ---- orders ------------------------------------------------------------------------------------------------

public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = EndpointAuth.Scheme)] async (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService svc) =>
            {
                var ship = request.ShipTo is null ? null : new Address(request.ShipTo.Street, request.ShipTo.City, request.ShipTo.State ?? "", request.ShipTo.Country, request.ShipTo.ZipCode);
                var order = await svc.PlaceOrderAsync(EndpointAuth.Caller(user),
                    (request.Items ?? []).Select(i => new PlaceOrderLine(i.CatalogItemId, i.Quantity)).ToList(), ship);
                return Results.Created($"api/my-orders", order);
            })
            .Produces<OrderView>(StatusCodes.Status201Created).WithTags("PaymentEndpoints");
}

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = EndpointAuth.Scheme)] async (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService svc) =>
                Results.Ok(await svc.PayAsync(EndpointAuth.Caller(user), orderId, new PayInput(request.Card?.ToDetails(), request.PaymentMethodId))))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
}

public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = EndpointAuth.Admin, AuthenticationSchemes = EndpointAuth.Scheme)] async (int orderId, PaymentService svc) =>
                Results.Ok(await svc.FulfilAsync(orderId)))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
}

public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = EndpointAuth.Admin, AuthenticationSchemes = EndpointAuth.Scheme)] async (int orderId, PaymentService svc) =>
                Results.Ok(await svc.CancelAsync(orderId)))
            .Produces<OrderView>().WithTags("PaymentEndpoints");
}

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = EndpointAuth.Scheme)] async (int orderId, RefundRequestDto request, ClaimsPrincipal user, PaymentService svc) =>
            {
                var (order, refund) = await svc.RefundAsync(EndpointAuth.Caller(user), orderId, request.IdempotencyKey, request.Amount);
                return Results.Ok(new RefundResponse(refund.RefundId, refund.Status, refund.Amount, refund.Currency, refund.IdempotencyKey, order));
            })
            .Produces<RefundResponse>().WithTags("PaymentEndpoints");
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = EndpointAuth.Scheme)] async (ClaimsPrincipal user, PaymentService svc) =>
                Results.Ok(new { orders = await svc.MyOrdersAsync(EndpointAuth.Caller(user)) }))
            .WithTags("PaymentEndpoints");
}

// ---- reconciliation ----------------------------------------------------------------------------------------

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/reconciliation",
            [Authorize(Roles = EndpointAuth.Admin, AuthenticationSchemes = EndpointAuth.Scheme)] async (DateTimeOffset from, DateTimeOffset to, ReconciliationService svc, CancellationToken ct) =>
                Results.Ok(await svc.RunAsync(from, to, ct)))
            .Produces<ReconciliationReport>().WithTags("PaymentEndpoints");
}

// ---- saved cards -------------------------------------------------------------------------------------------

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = EndpointAuth.Scheme)] async (CardDto request, ClaimsPrincipal user, SavedCardService svc) =>
            {
                var saved = await svc.SaveAsync(EndpointAuth.Caller(user), request.ToDetails());
                return Results.Created($"api/payment-methods", saved);
            })
            .Produces<SavedCardView>(StatusCodes.Status201Created).WithTags("PaymentEndpoints");
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = EndpointAuth.Scheme)] async (ClaimsPrincipal user, SavedCardService svc) =>
                Results.Ok(new { paymentMethods = await svc.ListAsync(EndpointAuth.Caller(user)) }))
            .WithTags("PaymentEndpoints");
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = EndpointAuth.Scheme)] async (string paymentMethodId, ClaimsPrincipal user, SavedCardService svc) =>
            {
                await svc.DeleteAsync(EndpointAuth.Caller(user), paymentMethodId);
                return Results.Ok(new { paymentMethodId, deleted = true });
            })
            .WithTags("PaymentEndpoints");
}
