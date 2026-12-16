using System.Text.Json.Serialization;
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

public class PayOrderRequest : PayOrderInput
{
    [JsonIgnore]
    public string Caller { get; set; } = string.Empty;
}

/// <summary>
/// Authorizes (places a hold for) the order total using a one-off card or a saved card.
/// </summary>
public class PayOrderEndpoint : IEndpoint<IResult, PayOrderRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/pay",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PayOrderRequest request, HttpContext httpContext, IPaymentService paymentService) =>
            {
                request.Caller = httpContext.User.Identity?.Name ?? string.Empty;
                return await HandleAsync(orderId, request, paymentService);
            })
            .Produces<OrderDto>()
            .WithTags("OrdersEndpoints");
    }

    public async Task<IResult> HandleAsync(PayOrderRequest request, IPaymentService paymentService)
    {
        return await HandleAsync(0, request, paymentService);
    }

    private static async Task<IResult> HandleAsync(int orderId, PayOrderRequest request,
        IPaymentService paymentService)
    {
        var order = await paymentService.PayOrderAsync(request.Caller, orderId, request);
        return Results.Ok(order);
    }
}
