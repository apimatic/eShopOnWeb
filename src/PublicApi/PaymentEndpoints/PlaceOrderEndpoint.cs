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

public record PlaceOrderRequest(string BuyerId, PlaceOrderInput Body);

/// <summary>Places an order from catalog items (state: AwaitingPayment).</summary>
public class PlaceOrderEndpoint : IEndpoint<IResult, PlaceOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderInput body, ClaimsPrincipal user, PaymentService svc) =>
                await PaymentResults.Run(() => HandleAsync(new PlaceOrderRequest(PaymentResults.Buyer(user), body), svc)))
            .Produces<OrderDto>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PlaceOrderRequest request, PaymentService svc)
    {
        var order = await svc.PlaceOrderAsync(request.BuyerId, request.Body);
        return Results.Json(order, statusCode: StatusCodes.Status201Created);
    }
}
