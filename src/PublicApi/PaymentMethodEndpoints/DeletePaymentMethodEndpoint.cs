using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class DeletePaymentMethodEndpoint : IEndpoint<IResult, HttpContext, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentService paymentService) =>
            {
                return await HandleAsync(httpContext, paymentService);
            })
            .Produces(StatusCodes.Status204NoContent)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext httpContext, IPaymentService paymentService)
    {
        var paymentMethodId = ParseRouteId(httpContext, "paymentMethodId");
        var ownerId = PaymentRequestReader.GetUserName(httpContext);
        await paymentService.DeletePaymentMethodAsync(paymentMethodId, ownerId, httpContext.RequestAborted);
        return Results.NoContent();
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
