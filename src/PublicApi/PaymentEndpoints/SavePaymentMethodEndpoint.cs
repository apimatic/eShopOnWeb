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

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, IPaymentService paymentService, HttpContext httpContext, CancellationToken cancellationToken) =>
            {
                var userId = PaymentEndpointHelpers.GetUserId(httpContext);
                var card = PaymentEndpointHelpers.ResolveCard(request);
                var saved = await paymentService.SavePaymentMethodAsync(userId, card, cancellationToken);
                var response = new SavePaymentMethodResponse
                {
                    PaymentMethodId = saved.Id,
                    Brand = saved.Brand,
                    Last4 = saved.Last4,
                    Expiry = saved.Expiry,
                    CardholderName = saved.CardholderName,
                    CreatedAt = saved.CreatedAt
                };
                return Results.Created($"/api/payment-methods/{saved.Id}", response);
            })
            .Produces<SavePaymentMethodResponse>()
            .WithTags("PaymentEndpoints");
    }
}
