using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrdersEndpoints;

/// <summary>
/// Authorizes the order total (places a hold) without capturing funds.
/// </summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, ClaimsPrincipal user, IPaymentService paymentService) =>
            {
                return await HandleAsync(orderId, request, user, paymentService);
            })
            .Produces<OrderPaymentView>()
            .WithTags("OrdersEndpoints");
    }

    private async Task<IResult> HandleAsync(int orderId, PayOrderRequest request, ClaimsPrincipal user,
        IPaymentService paymentService)
    {
        var result = await paymentService.PayOrderAsync(user.GetBuyerId(), orderId, request.ToInput(),
            CancellationToken.None);
        return Results.Ok(result);
    }
}
