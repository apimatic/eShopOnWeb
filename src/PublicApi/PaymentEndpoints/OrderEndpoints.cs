using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PlaceOrderRequest : CallerRequest
{
    public List<OrderLineInput>? Items { get; set; }
    public AddressDto? ShipToAddress { get; set; }
}

/// <summary>POST /api/orders — place an order from catalog items; it starts awaiting payment.</summary>
public class PlaceOrderEndpoint : IEndpoint<IResult, PlaceOrderRequest, PaymentService>
{
    private readonly ILogger<PlaceOrderEndpoint> _logger;
    public PlaceOrderEndpoint(ILogger<PlaceOrderEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                if (CallerRequest.NameOf(user) is not { } name) return PaymentApi.Unauthorized();
                request.Buyer = name; request.Ct = ct;
                return await HandleAsync(request, svc);
            })
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(PlaceOrderRequest request, PaymentService svc) =>
        PaymentApi.Run(_logger, () => svc.PlaceOrderAsync(request.Buyer, request.Items, request.ShipToAddress, request.Ct), StatusCodes.Status201Created);
}

public class PayOrderRequest : CallerRequest
{
    public int OrderId { get; set; }
    /// <summary>Pay with one of the caller's saved cards...</summary>
    public string? PaymentMethodId { get; set; }
    /// <summary>...or with a one-off card (exactly one of the two).</summary>
    public CardDto? Card { get; set; }
}

/// <summary>POST /api/orders/{orderId}/pay — authorize (hold) the order total; nothing is taken yet.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentService>
{
    private readonly ILogger<PayOrderEndpoint> _logger;
    public PayOrderEndpoint(ILogger<PayOrderEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                if (CallerRequest.NameOf(user) is not { } name) return PaymentApi.Unauthorized();
                request.Buyer = name; request.Ct = ct; request.OrderId = orderId;
                return await HandleAsync(request, svc);
            })
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(PayOrderRequest request, PaymentService svc) =>
        PaymentApi.Run(_logger, async () =>
        {
            int? cardId = null;
            if (request.PaymentMethodId is not null)
                cardId = PaymentApi.ParseId(request.PaymentMethodId)
                         ?? throw new PaymentException(404, "payment_method_not_found", "Saved card not found.");
            return await svc.PayAsync(request.Buyer, request.OrderId, cardId, request.Card, request.Ct);
        });
}

public class RefundOrderRequest : CallerRequest
{
    public int OrderId { get; set; }
    /// <summary>Caller-supplied key: repeating a request with the same key never refunds twice.</summary>
    public string? IdempotencyKey { get; set; }
    /// <summary>Omit for a full refund of what is still refundable.</summary>
    public decimal? Amount { get; set; }
}

/// <summary>POST /api/orders/{orderId}/refunds — refund the captured payment, fully or partly.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    private readonly ILogger<RefundOrderEndpoint> _logger;
    public RefundOrderEndpoint(ILogger<RefundOrderEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderRequest request, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                if (CallerRequest.NameOf(user) is not { } name) return PaymentApi.Unauthorized();
                request.Buyer = name; request.Ct = ct; request.OrderId = orderId;
                return await HandleAsync(request, svc);
            })
            .Produces<PaymentService.RefundOutcome>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService svc) =>
        PaymentApi.Run(_logger, () => svc.RefundAsync(request.Buyer, request.OrderId, request.IdempotencyKey, request.Amount, request.Ct));
}

public class MyOrdersRequest : CallerRequest { }

/// <summary>GET /api/my-orders — the caller's orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, MyOrdersRequest, PaymentService>
{
    private readonly ILogger<MyOrdersEndpoint> _logger;
    public MyOrdersEndpoint(ILogger<MyOrdersEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
            {
                if (CallerRequest.NameOf(user) is not { } name) return PaymentApi.Unauthorized();
                return await HandleAsync(new MyOrdersRequest { Buyer = name, Ct = ct }, svc);
            })
            .Produces<IReadOnlyList<OrderView>>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(MyOrdersRequest request, PaymentService svc) =>
        PaymentApi.Run(_logger, () => svc.MyOrdersAsync(request.Buyer, request.Ct));
}
