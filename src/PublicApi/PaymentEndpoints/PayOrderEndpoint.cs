using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PayOrderRequest : BaseRequest
{
    public int OrderId { get; init; }
    public string BuyerId { get; init; } = string.Empty;
    public PayOrderRequestBody Body { get; init; } = new();
}

/// <summary>
/// Authorizes (holds, does not take) the order total with a card or one of the shopper's saved cards
/// </summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequestBody body, ClaimsPrincipal user, PaymentService service) =>
            {
                return await HandleAsync(new PayOrderRequest { OrderId = orderId, BuyerId = user.Identity!.Name!, Body = body }, service);
            })
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, PaymentService service)
    {
        // Not bound to the HTTP request's abort token on purpose: a hang-up must not cut a hold PayPal is placing.
        return Results.Ok(await service.Pay(request.OrderId, request.BuyerId, request.Body, default));
    }
}
