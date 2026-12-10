using System.Security.Claims;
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

public class PayOrderRequest : BaseRequest
{
    /// <summary>Card details for a one-off payment. Either this or <see cref="PaymentMethodId"/>.</summary>
    public CardInput? Card { get; set; }

    /// <summary>One of the caller's saved cards (from POST /api/payment-methods). Either this or <see cref="Card"/>.</summary>
    public int? PaymentMethodId { get; set; }

    internal int OrderId { get; set; }
    internal string BuyerId { get; set; } = string.Empty;
    internal CancellationToken CancellationToken { get; set; }

    public override string ToString() => $"PayOrderRequest {{ OrderId = {OrderId}, PaymentMethodId = {PaymentMethodId}, Card = {(Card is null ? "none" : "redacted")} }}";
}

/// <summary>
/// Authorizes the order total on the caller's card: PayPal holds the money, nothing is taken yet.
/// A repeat (double click) never authorizes twice.
/// </summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, OrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, OrderPaymentService service, CancellationToken ct) =>
            {
                request.OrderId = orderId;
                request.BuyerId = PaymentResults.BuyerId(user);
                request.CancellationToken = ct;
                return await HandleAsync(request, service);
            })
            .Produces<OrderResponse>()
            .Produces<OrderResponse>(StatusCodes.Status202Accepted)
            .Produces<OrderResponse>(StatusCodes.Status402PaymentRequired)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, OrderPaymentService service)
    {
        var card = request.Card?.ToCardDetails();
        var result = await service.PayAsync(request.BuyerId, request.OrderId, card, request.PaymentMethodId, request.CancellationToken);
        return PaymentResults.ForOutcome(result.Outcome, OrderResponse.From(result.Order, service.Currency, request.CorrelationId(), result));
    }
}
