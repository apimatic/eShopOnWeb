using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Shared plumbing for the payment endpoints (identity from the JWT, one place for auth attributes).</summary>
internal static class PaymentEndpointSupport
{
    public const string Scheme = JwtBearerDefaults.AuthenticationScheme;
    public const string Admin = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    public const string Tag = "PaymentEndpoints";

    public static string Buyer(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentException(401, "The token carries no user identity.");
}

public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                var lines = (request.Items ?? new()).Select(i => new PaymentService.OrderLine(i.CatalogItemId, i.Quantity)).ToList();
                var ship = request.ShipTo is null ? null
                    : new PaymentService.ShipTo(request.ShipTo.Street, request.ShipTo.City, request.ShipTo.State, request.ShipTo.Country, request.ShipTo.ZipCode);
                return Results.Ok(await svc.PlaceOrderAsync(PaymentEndpointSupport.Buyer(user), lines, ship, ct));
            }).Produces<OrderView>().WithTags(PaymentEndpointSupport.Tag);
    }
}

public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (int orderId, PayRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                var card = request.Card?.ToInput();
                return Results.Ok(await svc.PayAsync(PaymentEndpointSupport.Buyer(user), orderId,
                    new PaymentService.PayInput(card, request.PaymentMethodId), ct));
            }).Produces<OrderView>().WithTags(PaymentEndpointSupport.Tag);
    }
}

public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = PaymentEndpointSupport.Admin, AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (int orderId, PaymentService svc, CancellationToken ct) => Results.Ok(await svc.FulfilAsync(orderId, ct)))
            .Produces<OrderView>().WithTags(PaymentEndpointSupport.Tag);
    }
}

public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = PaymentEndpointSupport.Admin, AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (int orderId, PaymentService svc, CancellationToken ct) => Results.Ok(await svc.CancelAsync(orderId, ct)))
            .Produces<OrderView>().WithTags(PaymentEndpointSupport.Tag);
    }
}

public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (int orderId, RefundRequestBody request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Results.Ok(await svc.RefundAsync(PaymentEndpointSupport.Buyer(user), orderId, request.IdempotencyKey, request.Amount, ct)))
            .Produces<PaymentService.RefundResult>().WithTags(PaymentEndpointSupport.Tag);
    }
}

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Results.Ok(await svc.MyOrdersAsync(PaymentEndpointSupport.Buyer(user), ct)))
            .Produces<System.Collections.Generic.IReadOnlyList<OrderView>>().WithTags(PaymentEndpointSupport.Tag);
    }
}

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = PaymentEndpointSupport.Admin, AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (DateTimeOffset from, DateTimeOffset to, PaymentService svc, CancellationToken ct) =>
                Results.Ok(await svc.ReconcileAsync(from, to, ct)))
            .Produces<ReconciliationReport>().WithTags(PaymentEndpointSupport.Tag);
    }
}

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (CardDto card, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Results.Ok(await svc.SaveCardAsync(PaymentEndpointSupport.Buyer(user), card.ToInput(), ct)))
            .Produces<SavedCardView>().WithTags(PaymentEndpointSupport.Tag);
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                Results.Ok(await svc.ListCardsAsync(PaymentEndpointSupport.Buyer(user), ct)))
            .Produces<System.Collections.Generic.IReadOnlyList<SavedCardView>>().WithTags(PaymentEndpointSupport.Tag);
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                await svc.DeleteCardAsync(PaymentEndpointSupport.Buyer(user), paymentMethodId, ct);
                return Results.NoContent();
            }).WithTags(PaymentEndpointSupport.Tag);
    }
}
