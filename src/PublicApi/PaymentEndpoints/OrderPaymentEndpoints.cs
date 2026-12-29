using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.PayPal;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>POST /api/orders — place an order awaiting payment (shopper).</summary>
public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (CreateOrderBody body, ClaimsPrincipal user, PaymentService payments, ILogger<CreateOrderEndpoint> logger, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(user, logger, async name =>
                {
                    var orderId = await payments.CreateOrderAsync(name, body, ct);
                    return Results.Created($"api/my-orders", new { orderId });
                }))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/pay — authorize (hold) the order total (shopper).</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (int orderId, PayBody body, ClaimsPrincipal user, PaymentService payments, ILogger<PayOrderEndpoint> logger, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(user, logger, async name =>
                    Results.Ok(await payments.PayAsync(name, orderId, body, ct))))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/fulfil — operator: capture the held money.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (int orderId, PaymentService payments, ILogger<FulfilOrderEndpoint> logger, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(logger, async () =>
                    Results.Ok(await payments.FulfilAsync(orderId, ct))))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/cancel — operator: release the held money before fulfilment.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (int orderId, PaymentService payments, ILogger<CancelOrderEndpoint> logger, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(logger, async () =>
                    Results.Ok(await payments.CancelAsync(orderId, ct))))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST /api/orders/{orderId}/refunds — refund a fulfilled order, fully or partly (shopper's own order).</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (int orderId, RefundBody body, ClaimsPrincipal user, PaymentService payments, ILogger<RefundOrderEndpoint> logger, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(user, logger, async name =>
                {
                    var (refund, order) = await payments.RefundAsync(name, orderId, body, ct);
                    return Results.Ok(new { refundId = refund.RefundId, refund, order });
                }))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>GET /api/my-orders — the caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (ClaimsPrincipal user, PaymentService payments, ILogger<MyOrdersEndpoint> logger, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(user, logger, async name =>
                    Results.Ok(new { orders = await payments.MyOrdersAsync(name, ct) })))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>GET /api/reconciliation?from=&amp;to= — operator: PayPal's transactions lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (System.DateTimeOffset from, System.DateTimeOffset to, PaymentService payments, ILogger<ReconciliationEndpoint> logger, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(logger, async () =>
                    Results.Ok(await payments.ReconcileAsync(from, to, ct))))
            .WithTags("PaymentEndpoints");
    }
}

/// <summary>POST/GET/DELETE api/payment-methods — saved cards (shopper's own).</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (CardInput card, ClaimsPrincipal user, PaymentService payments, ILogger<SavePaymentMethodEndpoint> logger, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(user, logger, async name =>
                {
                    var saved = await payments.SaveCardAsync(name, card, ct);
                    return Results.Created($"api/payment-methods", new
                    {
                        paymentMethodId = saved.PaymentMethodId,
                        brand = saved.Brand,
                        last4 = saved.Last4,
                        expiry = saved.Expiry,
                        description = saved.Description
                    });
                }))
            .WithTags("PaymentEndpoints");
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (ClaimsPrincipal user, PaymentService payments, ILogger<ListPaymentMethodsEndpoint> logger, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(user, logger, async name =>
                    Results.Ok(new { paymentMethods = await payments.ListCardsAsync(name, ct) })))
            .WithTags("PaymentEndpoints");
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = PaymentEndpointSupport.Scheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentService payments, ILogger<DeletePaymentMethodEndpoint> logger, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(user, logger, async name =>
                {
                    await payments.DeleteCardAsync(name, paymentMethodId, ct);
                    return Results.NoContent();
                }))
            .WithTags("PaymentEndpoints");
    }
}
