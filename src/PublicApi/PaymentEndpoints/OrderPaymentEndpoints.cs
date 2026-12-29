using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Places an order from catalog items; it starts in AwaitingPayment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
            {
                var owner = user.OwnerId() ?? throw new PaymentException(401, "Unknown caller.");
                var lines = request.Items?.Select(i => new OrderLineRequest(i.CatalogItemId, i.Quantity)).ToList();
                return Results.Ok(await payments.PlaceOrderAsync(owner, lines, request.ShipToAddress?.ToAddress(), ct));
            })
            .Produces<OrderView>()
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>The caller's own orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
            {
                var owner = user.OwnerId() ?? throw new PaymentException(401, "Unknown caller.");
                return Results.Ok(await payments.MyOrdersAsync(owner, ct));
            })
            .Produces<OrderView[]>()
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>Authorizes (holds) the order total on a one-off card or one of the caller's saved cards. Does not capture.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService payments, CancellationToken ct) =>
            {
                var owner = user.OwnerId() ?? throw new PaymentException(401, "Unknown caller.");
                // A hung-up client must not abort a payment PayPal may already be carrying out.
                return Results.Ok(await payments.PayAsync(owner, orderId, request.ResolveCard(), request.PaymentMethodId, CancellationToken.None));
            })
            .Produces<OrderView>()
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>Operator: marks the order fulfilled and captures the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService payments) =>
                Results.Ok(await payments.FulfilAsync(orderId, CancellationToken.None)))
            .Produces<OrderView>()
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>Operator: cancels before fulfilment; the held funds are released.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService payments) =>
                Results.Ok(await payments.CancelAsync(orderId, CancellationToken.None)))
            .Produces<OrderView>()
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>Refunds a captured payment, in full or in part, under a caller-supplied idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, ClaimsPrincipal user, PaymentService payments) =>
            {
                var owner = user.OwnerId() ?? throw new PaymentException(401, "Unknown caller.");
                return Results.Ok(await payments.RefundAsync(owner, orderId, request.IdempotencyKey, request.Amount, CancellationToken.None));
            })
            .Produces<RefundView>()
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>Operator: PayPal's transaction records for a range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            ([FromQuery(Name = "from")] DateTimeOffset? fromDate, [FromQuery(Name = "to")] DateTimeOffset? toDate,
             PaymentService payments, CancellationToken ct) =>
            {
                if (fromDate is null || toDate is null)
                    throw new PaymentException(400, "Query parameters 'from' and 'to' (ISO-8601 date-times) are required.");
                return Results.Ok(await payments.ReconcileAsync(fromDate.Value, toDate.Value, ct));
            })
            .Produces<ReconciliationReport>()
            .WithTags("OrderPaymentEndpoints");
    }
}
