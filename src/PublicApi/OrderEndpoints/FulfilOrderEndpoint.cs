using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class OrderActionRequest : BaseRequest
{
    public OrderActionRequest(int orderId, CancellationToken cancellationToken)
    {
        OrderId = orderId;
        CancellationToken = cancellationToken;
    }

    public int OrderId { get; }
    public CancellationToken CancellationToken { get; }
}

/// <summary>
/// Operator action: marks the order fulfilled and captures the held funds. The response shows the captured
/// amount, PayPal's fee and the net proceeds as PayPal reported them.
/// </summary>
public class FulfilOrderEndpoint : IEndpoint<IResult, OrderActionRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service, CancellationToken ct) =>
            {
                return await HandleAsync(new OrderActionRequest(orderId, ct), service);
            })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, OrderPaymentService service)
    {
        var result = await service.FulfilAsync(request.OrderId, request.CancellationToken);
        var body = OrderResponse.From(result.Order, service.Currency, request.CorrelationId(), result);
        return result.Outcome == PaymentActionOutcome.Declined
            ? Results.Json(body, statusCode: StatusCodes.Status422UnprocessableEntity)
            : PaymentResults.ForOutcome(result.Outcome, body);
    }
}

/// <summary>Operator action: cancels the order before fulfilment and releases the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint<IResult, OrderActionRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, OrderPaymentService service, CancellationToken ct) =>
            {
                return await HandleAsync(new OrderActionRequest(orderId, ct), service);
            })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(OrderActionRequest request, OrderPaymentService service)
    {
        var result = await service.CancelAsync(request.OrderId, request.CancellationToken);
        return PaymentResults.ForOutcome(result.Outcome, OrderResponse.From(result.Order, service.Currency, request.CorrelationId(), result));
    }
}
