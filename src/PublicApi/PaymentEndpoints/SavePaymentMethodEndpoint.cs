using System.Security.Claims;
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
            (SavePaymentMethodRequest request, ClaimsPrincipal user, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var ownerId = PaymentEndpointHelpers.GetUserName(user);
                if (string.IsNullOrWhiteSpace(ownerId))
                {
                    return Results.Unauthorized();
                }

                var card = PaymentEndpointHelpers.GetCardInput(request);
                var saved = await paymentService.SavePaymentMethodAsync(ownerId!, card, cancellationToken);
                var response = PaymentEndpointHelpers.BuildPaymentMethodResponse(saved);
                return Results.Created($"/api/payment-methods/{saved.Id}", response);
            })
            .WithTags("PaymentMethodEndpoints");
    }
}
