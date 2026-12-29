using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

// Shopper endpoints: any authenticated JWT, acting only on the caller's own data.
// Operator endpoints (fulfil, cancel, reconciliation): administrators only.

public class PlaceOrderEndpoint : IEndpoint<IResult, (string Buyer, PlaceOrderRequest Request), IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, IPaymentService payments) =>
                await HandleAsync((Caller.Id(user), request), payments))
            .Produces<PlaceOrderResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync((string Buyer, PlaceOrderRequest Request) request, IPaymentService payments)
    {
        var items = (request.Request.Items ?? new()).Select(i => new OrderLineInput(i.CatalogItemId, i.Quantity)).ToList();
        var orderId = await payments.PlaceOrderAsync(request.Buyer, items, CancellationToken.None);
        var order = (await payments.GetMyOrdersAsync(request.Buyer, CancellationToken.None)).First(o => o.OrderId == orderId);
        return Results.Created($"api/my-orders", new PlaceOrderResponse(orderId, order.Status, order.Total));
    }
}

public class MyOrdersEndpoint : IEndpoint<IResult, string, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IPaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.GetMyOrdersAsync(Caller.Id(user), ct)))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(string buyer, IPaymentService payments) =>
        Results.Ok(await payments.GetMyOrdersAsync(buyer, CancellationToken.None));
}

public class PayOrderEndpoint : IEndpoint<IResult, (string Buyer, int OrderId, PayOrderRequest Request), IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, IPaymentService payments) =>
                await HandleAsync((Caller.Id(user), orderId, request), payments))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync((string Buyer, int OrderId, PayOrderRequest Request) r, IPaymentService payments) =>
        Results.Ok(await payments.PayAsync(r.Buyer, r.OrderId, r.Request.Card?.ToInput(), r.Request.PaymentMethodId, CancellationToken.None));
}

public class FulfilOrderEndpoint : IEndpoint<IResult, int, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, IPaymentService payments) => await HandleAsync(orderId, payments))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, IPaymentService payments) =>
        Results.Ok(await payments.FulfilAsync(orderId, CancellationToken.None));
}

public class CancelOrderEndpoint : IEndpoint<IResult, int, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, IPaymentService payments) => await HandleAsync(orderId, payments))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(int orderId, IPaymentService payments) =>
        Results.Ok(await payments.CancelAsync(orderId, CancellationToken.None));
}

public class RefundOrderEndpoint : IEndpoint<IResult, (string Buyer, int OrderId, RefundOrderRequest Request), IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, ClaimsPrincipal user, HttpRequest http, IPaymentService payments) =>
            {
                // the key may also arrive as an Idempotency-Key header
                var key = request.IdempotencyKey ?? http.Headers["Idempotency-Key"].FirstOrDefault();
                return await HandleAsync((Caller.Id(user), orderId, request with { IdempotencyKey = key }), payments);
            })
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync((string Buyer, int OrderId, RefundOrderRequest Request) r, IPaymentService payments) =>
        Results.Ok(await payments.RefundAsync(r.Buyer, r.OrderId, r.Request.IdempotencyKey ?? "", r.Request.Amount, CancellationToken.None));
}

public class ReconciliationEndpoint : IEndpoint<IResult, (string From, string To), IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, IPaymentService payments, CancellationToken ct) =>
            {
                var f = Parse(from, "from");
                var t = Parse(to, "to");
                return Results.Ok(await payments.ReconcileAsync(f, t, ct));
            })
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync((string From, string To) request, IPaymentService payments) =>
        throw new NotSupportedException();

    private static DateTimeOffset Parse(string? value, string name)
    {
        // an unencoded '+' in a query string arrives as a space
        if (value is not null && DateTimeOffset.TryParse(value.Trim().Replace(' ', '+'), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return parsed;
        throw PaymentException.BadRequest($"'{name}' must be an ISO-8601 date-time.");
    }
}

public class SavePaymentMethodEndpoint : IEndpoint<IResult, (string Shopper, CardDto Card), ISavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CardDto card, ClaimsPrincipal user, ISavedCardService cards) => await HandleAsync((Caller.Id(user), card), cards))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync((string Shopper, CardDto Card) r, ISavedCardService cards) =>
        Results.Created("api/payment-methods", await cards.SaveAsync(r.Shopper, r.Card.ToInput(), CancellationToken.None));
}

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, string, ISavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISavedCardService cards) => await HandleAsync(Caller.Id(user), cards))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(string shopper, ISavedCardService cards)
    {
        var list = await cards.ListAsync(shopper, CancellationToken.None);
        return Results.Ok(new SavedCardsResponse(list.Cards, list.TotalItems, list.Truncated));
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint<IResult, (string Shopper, string Id), ISavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, ISavedCardService cards) =>
                await HandleAsync((Caller.Id(user), paymentMethodId), cards))
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync((string Shopper, string Id) r, ISavedCardService cards)
    {
        await cards.DeleteAsync(r.Shopper, r.Id, CancellationToken.None);
        return Results.NoContent();
    }
}
