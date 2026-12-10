using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PlaceOrderRequest
{
    public List<OrderLineInput>? Items { get; set; }
    public ShipToInput? ShipToAddress { get; set; }
}

public class PlaceOrderResponse
{
    public int OrderId { get; set; }
    public decimal Total { get; set; }
    public string Currency { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
}

/// <summary>Places an order from catalog items. The order starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (PlaceOrderRequest request, ClaimsPrincipal user, OrderPlacementService service, PayPalOptions options, CancellationToken ct) =>
                {
                    var order = await service.PlaceAsync(user.Identity?.Name, request.Items, request.ShipToAddress, ct);
                    var response = new PlaceOrderResponse
                    {
                        OrderId = order.Id,
                        Total = order.Total(),
                        Currency = options.Currency,
                        PaymentStatus = Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate.PaymentStatus.AwaitingPayment,
                    };
                    return Results.Created($"api/my-orders", response);
                })
            .Produces<PlaceOrderResponse>(StatusCodes.Status201Created)
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>The caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
                    Results.Ok(await service.MyOrdersAsync(user.Identity?.Name, ct)))
            .Produces<IReadOnlyList<OrderView>>()
            .WithTags("OrderPaymentEndpoints");
    }
}

public class PayOrderRequest
{
    /// <summary>A saved card of the caller. Mutually exclusive with <see cref="Card"/>.</summary>
    public string? PaymentMethodId { get; set; }
    /// <summary>One-off card details. Never stored, never logged.</summary>
    public CardInput? Card { get; set; }

    public override string ToString() => "[pay request]";
}

/// <summary>Authorizes (holds) the order total on a one-off or saved card.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int orderId, PayOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
                    Results.Ok(await service.PayAsync(user.Identity?.Name, orderId, request.PaymentMethodId, request.Card, ct)))
            .Produces<OrderView>()
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>Operator: captures the authorized payment (renewing a stale authorization first).</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
                [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int orderId, OrderPaymentService service, CancellationToken ct) =>
                    Results.Ok(await service.FulfilAsync(orderId, ct)))
            .Produces<OrderView>()
            .WithTags("OrderPaymentEndpoints");
    }
}

/// <summary>Operator: cancels before fulfilment, releasing the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
                [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int orderId, OrderPaymentService service, CancellationToken ct) =>
                    Results.Ok(await service.CancelAsync(orderId, ct)))
            .Produces<OrderView>()
            .WithTags("OrderPaymentEndpoints");
    }
}

public class RefundOrderRequest
{
    /// <summary>Omit to refund everything that is still refundable.</summary>
    public decimal? Amount { get; set; }
    /// <summary>Caller-supplied key (also accepted as the Idempotency-Key header).</summary>
    public string? IdempotencyKey { get; set; }
}

public class RefundOrderResponse
{
    public string? RefundId { get; set; }
    public OrderView? Order { get; set; }
}

/// <summary>Refunds a captured payment, fully or partly, once per idempotency key.</summary>
public class RefundOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/refunds",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int orderId, RefundOrderRequest request, HttpRequest http, ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
                {
                    var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? http.Headers["Idempotency-Key"].FirstOrDefault() : request.IdempotencyKey;
                    var (view, refundId) = await service.RefundAsync(user.Identity?.Name, orderId, request.Amount, key, ct);
                    return Results.Ok(new RefundOrderResponse { RefundId = refundId, Order = view });
                })
            .Produces<RefundOrderResponse>()
            .WithTags("OrderPaymentEndpoints");
    }
}
