using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreateOrderRequest : BaseRequest
{
    public string Shopper { get; init; } = string.Empty;
    public CreateOrderInput Body { get; init; } = default!;
}

/// <summary>Places an order from catalog items; it starts awaiting payment.</summary>
public class CreateOrderEndpoint : IEndpoint<IResult, CreateOrderRequest, IOrderPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateOrderInput body, ClaimsPrincipal user, IOrderPaymentService service) =>
            {
                return await HandleAsync(new CreateOrderRequest { Shopper = PaymentResults.Shopper(user), Body = body }, service);
            })
            .Produces<OrderView>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(CreateOrderRequest request, IOrderPaymentService service) =>
        PaymentResults.RunAsync(async () =>
        {
            var order = await service.CreateOrderAsync(request.Shopper, request.Body);
            return Results.Json(new { orderId = order.OrderId, order }, statusCode: 201);
        });
}
