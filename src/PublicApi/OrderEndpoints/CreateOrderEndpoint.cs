using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class CreateOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, IPaymentService paymentService) =>
            {
                var shopperId = PaymentApiHelpers.GetCallerIdentity(context.User);
                var body = await PaymentApiHelpers.ReadJsonBodyAsync(context.Request, context.RequestAborted);
                if (!body.HasValue)
                {
                    throw new ApplicationCore.Exceptions.ApiException(400, "The request body is required.", "BODY_REQUIRED");
                }

                var items = PaymentApiHelpers.ParseOrderItems(body.Value);
                var shippingAddress = PaymentApiHelpers.ParseShippingAddress(body.Value);
                var result = await paymentService.CreateOrderAsync(shopperId, items, shippingAddress, context.RequestAborted);
                return Results.Created($"/api/orders/{result.OrderId}", PaymentApiHelpers.ToOrderResponse(result));
            })
            .WithTags("OrderEndpoints");
    }
}
