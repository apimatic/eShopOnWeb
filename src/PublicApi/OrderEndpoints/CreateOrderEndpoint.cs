using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderEndpoint : IEndpoint<IResult, HttpContext, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentService paymentService) =>
            {
                return await HandleAsync(httpContext, paymentService);
            })
            .Produces(StatusCodes.Status201Created)
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext httpContext, IPaymentService paymentService)
    {
        var body = await PaymentRequestReader.ReadBodyAsync(httpContext, httpContext.RequestAborted);
        var buyerId = PaymentRequestReader.GetUserName(httpContext);
        var items = PaymentRequestReader.ParseOrderItems(body);
        var shippingAddress = PaymentRequestReader.ParseShippingAddress(body);

        var order = await paymentService.CreateOrderAsync(
            buyerId,
            shippingAddress,
            items,
            httpContext.RequestAborted);

        return Results.Created($"/api/orders/{order.Id}", PaymentResponseBuilder.Order(order));
    }
}
