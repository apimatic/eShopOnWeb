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
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

// ---------------------------------------------------------------- POST /api/orders

public class CreateOrderBody
{
    public List<CreateOrderLine>? Items { get; set; }
    public ShipToDto? ShipToAddress { get; set; }
}
public record CreateOrderLine(int CatalogItemId, int Quantity);
public class ShipToDto
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}
public class CreateOrderRequest : BaseRequest
{
    public string BuyerId { get; init; } = "";
    public CreateOrderBody Body { get; init; } = new();
    public CancellationToken Ct { get; init; }
}

/// <summary>Places an order from catalog items; it starts awaiting payment.</summary>
public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderBody body, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new CreateOrderRequest { BuyerId = user.BuyerId(), Body = body ?? new(), Ct = ct }, svc))
            .Produces<OrderDto>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateOrderRequest request, PaymentService svc)
    {
        var lines = (request.Body.Items ?? new()).Select(i => new OrderLineInput(i.CatalogItemId, i.Quantity)).ToList();
        var s = request.Body.ShipToAddress;
        Address? ship = s is null ? null : new Address(s.Street ?? "Not provided", s.City ?? "Not provided", s.State ?? "", s.Country ?? "Not provided", s.ZipCode ?? "00000");
        var order = await svc.PlaceOrderAsync(request.BuyerId, lines, ship, request.Ct);
        var dto = new OrderWithPayment(order, null).ToDto(svc.Currency);
        return Results.Created($"api/my-orders", new { orderId = order.Id, order = dto, dto.Status, dto.Total, dto.Currency });
    }
}

// ----------------------------------------------------------- GET /api/my-orders

public class MyOrdersRequest : BaseRequest
{
    public string BuyerId { get; init; } = "";
    public CancellationToken Ct { get; init; }
}

public class MyOrdersEndpoint : IEndpoint<IResult, MyOrdersRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new MyOrdersRequest { BuyerId = user.BuyerId(), Ct = ct }, svc))
            .Produces<IReadOnlyList<OrderDto>>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(MyOrdersRequest request, PaymentService svc)
    {
        var orders = await svc.GetMyOrdersAsync(request.BuyerId, request.Ct);
        return Results.Ok(new { orders = orders.Select(o => o.ToDto(svc.Currency)).ToList() });
    }
}

// ------------------------------------------------- POST /api/orders/{id}/pay

public class PayOrderBody
{
    public PaymentCardDto? Card { get; set; }
    public string? PaymentMethodId { get; set; }
}
public class PayOrderRequest : BaseRequest
{
    public string BuyerId { get; init; } = "";
    public int OrderId { get; init; }
    public PayOrderBody Body { get; init; } = new();
    public CancellationToken Ct { get; init; }
}

/// <summary>Authorizes (holds) the order total on a card or a saved card. Repeating it never authorizes twice.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderBody body, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new PayOrderRequest { BuyerId = user.BuyerId(), OrderId = orderId, Body = body ?? new(), Ct = ct }, svc))
            .Produces<OrderDto>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, PaymentService svc)
    {
        var result = await svc.PayAsync(request.BuyerId, request.OrderId,
            new PayInput(request.Body.Card?.ToCardDetails(), request.Body.PaymentMethodId), request.Ct);
        return Results.Ok(result.ToDto(svc.Currency));
    }
}

// ------------------------------------------- POST /api/orders/{id}/refunds

public class RefundOrderBody
{
    public string? IdempotencyKey { get; set; }
    /// <summary>Omit for a refund of everything still refundable.</summary>
    public decimal? Amount { get; set; }
}
public class RefundOrderRequest : BaseRequest
{
    public string BuyerId { get; init; } = "";
    public int OrderId { get; init; }
    public string? IdempotencyKey { get; init; }
    public decimal? Amount { get; init; }
    public CancellationToken Ct { get; init; }
}

/// <summary>Refunds a fulfilled order in full or part. The same idempotency key never refunds twice.</summary>
public class RefundOrderEndpoint : IEndpoint<IResult, RefundOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/refunds",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, RefundOrderBody body, HttpRequest http, ClaimsPrincipal user, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new RefundOrderRequest
                {
                    BuyerId = user.BuyerId(),
                    OrderId = orderId,
                    IdempotencyKey = body?.IdempotencyKey ?? http.Headers["Idempotency-Key"].FirstOrDefault(),
                    Amount = body?.Amount,
                    Ct = ct
                }, svc))
            .Produces<object>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(RefundOrderRequest request, PaymentService svc)
    {
        var (refund, state) = await svc.RefundAsync(request.BuyerId, request.OrderId, request.IdempotencyKey ?? "", request.Amount, request.Ct);
        return Results.Ok(new
        {
            refundId = refund.PayPalRefundId,
            status = refund.Status,
            amount = refund.Amount,
            idempotencyKey = refund.IdempotencyKey,
            order = state.ToDto(svc.Currency)
        });
    }
}
