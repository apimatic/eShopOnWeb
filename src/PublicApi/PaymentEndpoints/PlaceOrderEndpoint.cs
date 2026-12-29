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

public class PlaceOrderRequest : BaseRequest
{
    public string BuyerId { get; init; } = string.Empty;
    public PlaceOrderRequestBody Body { get; init; } = new();
}

/// <summary>
/// Places an order from catalog items for the signed-in shopper; it starts in AwaitingPayment
/// </summary>
public class PlaceOrderEndpoint : IEndpoint<IResult, PlaceOrderRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlaceOrderRequestBody body, ClaimsPrincipal user, PaymentService service) =>
            {
                return await HandleAsync(new PlaceOrderRequest { BuyerId = user.Identity!.Name!, Body = body }, service);
            })
            .Produces<OrderView>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PlaceOrderRequest request, PaymentService service)
    {
        var order = await service.PlaceOrder(request.BuyerId, request.Body, default);
        return Results.Created($"api/my-orders", order);
    }
}
