using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var ownerId = PaymentRequestParser.RequireUserName(httpContext);
                var paymentMethods = await paymentService.GetPaymentMethodsAsync(ownerId, cancellationToken);
                return Results.Ok(new
                {
                    paymentMethods,
                    cards = paymentMethods,
                    count = paymentMethods.Count
                });
            })
            .Produces(StatusCodes.Status200OK)
            .WithTags("PaymentMethodEndpoints");
    }
}
