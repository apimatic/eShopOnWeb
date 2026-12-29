using System;
using System.Globalization;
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

public class OperatorOrderRequest : CallerRequest
{
    public int OrderId { get; set; }
}

/// <summary>POST /api/orders/{orderId}/fulfil — operator: mark fulfilled; the money is captured now.</summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, OperatorOrderRequest, PaymentService>
{
    private readonly ILogger<FulfilOrderEndpoint> _logger;
    public FulfilOrderEndpoint(ILogger<FulfilOrderEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new OperatorOrderRequest { OrderId = orderId, Ct = ct }, svc))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(OperatorOrderRequest request, PaymentService svc) =>
        PaymentApi.Run(_logger, () => svc.FulfilAsync(request.OrderId, request.Ct));
}

/// <summary>POST /api/orders/{orderId}/cancel — operator: cancel before fulfilment; the hold is released.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, OperatorOrderRequest, PaymentService>
{
    private readonly ILogger<CancelOrderEndpoint> _logger;
    public CancelOrderEndpoint(ILogger<CancelOrderEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new OperatorOrderRequest { OrderId = orderId, Ct = ct }, svc))
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(OperatorOrderRequest request, PaymentService svc) =>
        PaymentApi.Run(_logger, () => svc.CancelAsync(request.OrderId, request.Ct));
}

public class ReconciliationRequest : CallerRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}

/// <summary>GET /api/reconciliation?from&amp;to — operator: PayPal's transactions for a range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, PaymentService>
{
    private readonly ILogger<ReconciliationEndpoint> _logger;
    public ReconciliationEndpoint(ILogger<ReconciliationEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, PaymentService svc, CancellationToken ct) =>
                await HandleAsync(new ReconciliationRequest { From = from, To = to, Ct = ct }, svc))
            .Produces<object>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(ReconciliationRequest request, PaymentService svc) =>
        PaymentApi.Run(_logger, () =>
        {
            if (!TryParse(request.From, out var from) || !TryParse(request.To, out var to))
                throw new PaymentException(400, "invalid_request", "'from' and 'to' are required ISO-8601 date-times.");
            return svc.ReconcileAsync(from, to, request.Ct);
        });

    private static bool TryParse(string? s, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
}
