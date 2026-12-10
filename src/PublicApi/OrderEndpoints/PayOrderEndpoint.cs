using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class PayOrderRequest : BaseRequest
{
    /// <summary>Pay with one of the caller's saved cards ...</summary>
    public int? PaymentMethodId { get; set; }

    /// <summary>... or with card details for a one-off payment (exactly one of the two).</summary>
    public CardInput? Card { get; set; }

    [JsonIgnore] internal int OrderId { get; set; }
    [JsonIgnore] internal string BuyerId { get; set; } = "";
    [JsonIgnore] internal CancellationToken CancellationToken { get; set; }

    public override string ToString() => $"PayOrderRequest {{ OrderId = {OrderId}, PaymentMethodId = {PaymentMethodId} }}";
}

public class OrderResponse : BaseResponse
{
    public OrderResponse(System.Guid correlationId) : base(correlationId) { }
    public int OrderId { get; set; }
    public OrderDto Order { get; set; } = new();
}

/// <summary>
/// Authorizes the order total — a hold on the shopper's card, nothing is taken yet — with one-off card details or
/// one of the caller's saved cards.
/// </summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, OrderPaymentService>
{
    private readonly IPaymentGateway _gateway;

    public PayOrderEndpoint(IPaymentGateway gateway)
    {
        _gateway = gateway;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, CancellationToken cancellationToken) =>
            {
                request.OrderId = orderId;
                request.BuyerId = user.BuyerId();
                request.CancellationToken = cancellationToken;
                return await HandleAsync(request, service);
            })
            .Produces<OrderResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, OrderPaymentService service)
    {
        var card = request.Card?.ToCardDetails();
        var order = await service.PayAsync(request.BuyerId, request.OrderId, card, request.PaymentMethodId, request.CancellationToken);
        return Results.Ok(new OrderResponse(request.CorrelationId()) { OrderId = order.Id, Order = order.ToDto(_gateway.Currency) });
    }
}
