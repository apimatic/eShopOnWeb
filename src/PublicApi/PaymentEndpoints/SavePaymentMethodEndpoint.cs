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

/// <summary>
/// Saves a card for the signed-in shopper using PayPal vaulting.
/// </summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, HttpContext httpContext, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var buyerId = httpContext.User.Identity?.Name ?? string.Empty;
                var savedCard = await paymentService.SaveCardAsync(
                    buyerId,
                    request.ResolveCard(),
                    request.Alias,
                    cancellationToken);
                return Results.Created($"api/payment-methods/{savedCard.PaymentMethodId}", savedCard);
            })
            .Produces<SavedCardDto>(StatusCodes.Status201Created)
            .WithTags("PaymentEndpoints");
    }
}
