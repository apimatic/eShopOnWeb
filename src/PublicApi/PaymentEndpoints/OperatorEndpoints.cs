using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class OrderActionRequest : BaseRequest
{
    public int OrderId { get; init; }
    public CancellationToken Ct { get; init; }
}

/// <summary>Operator: marks the order fulfilled and takes the money (renewing a stale hold first).</summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new OrderActionRequest { OrderId = orderId, Ct = ct }, svc))
            .Produces<OrderDto>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, PaymentService svc) =>
        Results.Ok((await svc.FulfilAsync(request.OrderId, request.Ct)).ToDto(svc.Currency));
}

/// <summary>Operator: cancels before fulfilment; the held funds are released.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, OrderActionRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new OrderActionRequest { OrderId = orderId, Ct = ct }, svc))
            .Produces<OrderDto>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, PaymentService svc) =>
        Results.Ok((await svc.CancelAsync(request.OrderId, request.Ct)).ToDto(svc.Currency));
}

public class ReconciliationRequest : BaseRequest
{
    public DateTimeOffset From { get; init; }
    public DateTimeOffset To { get; init; }
    public CancellationToken Ct { get; init; }
}

/// <summary>Operator: PayPal's own transaction record for a range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, PaymentService svc, CancellationToken ct) =>
            {
                if (!DateTimeOffset.TryParse(from, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var f)
                    || !DateTimeOffset.TryParse(to, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t))
                    throw new PaymentException(400, "invalid_range", "'from' and 'to' are required ISO-8601 date-times.");
                return await HandleAsync(new ReconciliationRequest { From = f, To = t, Ct = ct }, svc);
            })
            .Produces<ReconciliationReport>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, PaymentService svc) =>
        Results.Ok(await svc.ReconcileAsync(request.From, request.To, request.Ct));
}
