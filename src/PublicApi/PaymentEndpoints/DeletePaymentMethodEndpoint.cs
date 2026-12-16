using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, IPaymentService paymentService, HttpContext httpContext, CancellationToken cancellationToken) =>
            {
                var userId = PaymentEndpointHelpers.GetUserId(httpContext);
                await paymentService.DeletePaymentMethodAsync(userId, paymentMethodId, cancellationToken);
                return Results.Ok(new DeletePaymentMethodResponse
                {
                    PaymentMethodId = paymentMethodId,
                    Deleted = true
                });
            })
            .Produces<DeletePaymentMethodResponse>()
            .WithTags("PaymentEndpoints");
    }
}
