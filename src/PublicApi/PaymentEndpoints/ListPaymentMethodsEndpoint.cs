using System.Linq;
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

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IPaymentService paymentService, HttpContext httpContext, CancellationToken cancellationToken) =>
            {
                var userId = PaymentEndpointHelpers.GetUserId(httpContext);
                var methods = await paymentService.GetPaymentMethodsAsync(userId, cancellationToken);
                var response = new ListPaymentMethodsResponse
                {
                    PaymentMethods = methods.Select(m => new PaymentMethodDto
                    {
                        PaymentMethodId = m.Id,
                        Brand = m.Brand,
                        Last4 = m.Last4,
                        Expiry = m.Expiry,
                        CardholderName = m.CardholderName,
                        CreatedAt = m.CreatedAt
                    }).ToList()
                };
                return Results.Ok(response);
            })
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentEndpoints");
    }
}
