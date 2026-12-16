using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class FulfilOrderEndpoint : IEndpoint<IResult, HttpContext, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentService paymentService) =>
            {
                return await HandleAsync(httpContext, paymentService);
            })
            .Produces(StatusCodes.Status200OK)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext httpContext, IPaymentService paymentService)
    {
        var orderId = ParseRouteId(httpContext, "orderId");
        var order = await paymentService.FulfilOrderAsync(orderId, httpContext.RequestAborted);
        return Results.Ok(PaymentResponseBuilder.Order(order));
    }

    private static int ParseRouteId(HttpContext httpContext, string name)
    {
        var value = httpContext.Request.RouteValues[name]?.ToString();
        if (!int.TryParse(value, out var id))
        {
            throw new Microsoft.eShopWeb.ApplicationCore.Exceptions.PaymentOperationException(400, $"Route parameter '{name}' must be an integer.");
        }
        return id;
    }
}
