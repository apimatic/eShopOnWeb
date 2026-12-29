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

public record BuyerRequest(string BuyerId);

/// <summary>The caller's own orders with their payment state.</summary>
public class MyOrdersEndpoint : IEndpoint<IResult, BuyerRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService svc) =>
                await PaymentResults.Run(() => HandleAsync(new BuyerRequest(PaymentResults.Buyer(user)), svc)))
            .Produces<OrderDto[]>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(BuyerRequest request, PaymentService svc) =>
        Results.Ok(new { orders = await svc.MyOrdersAsync(request.BuyerId) });
}
