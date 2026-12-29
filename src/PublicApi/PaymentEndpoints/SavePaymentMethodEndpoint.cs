using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Saves a card for the signed-in shopper (vaulted at PayPal; only a safe description is returned).</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SaveCardRequest request, HttpRequest http, ClaimsPrincipal user, PaymentMethodService methods, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(async () =>
                {
                    var card = await methods.SaveAsync(PaymentEndpointSupport.Caller(user), request, http.Headers["Idempotency-Key"].ToString(), ct);
                    return Results.Created($"api/payment-methods", new { paymentMethodId = card.PaymentMethodId, card });
                }))
            .WithTags("PaymentEndpoints");
    }
}
