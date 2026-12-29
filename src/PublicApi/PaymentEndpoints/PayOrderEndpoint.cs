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

public record PayOrderRequest(string BuyerId, int OrderId, PayInput Body);

/// <summary>Authorizes (holds, does not capture) the order total with a one-off card or one of the caller's saved cards.</summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayInput body, ClaimsPrincipal user, PaymentService svc) =>
                await PaymentResults.Run(() => HandleAsync(new PayOrderRequest(PaymentResults.Buyer(user), orderId, body), svc)))
            .Produces<OrderDto>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, PaymentService svc) =>
        Results.Ok(await svc.PayAsync(request.BuyerId, request.OrderId, request.Body));
}
