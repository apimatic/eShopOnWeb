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

/// <summary>Removes one of the caller's saved cards (at PayPal and locally).</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentMethodService methods, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(async () =>
                    await methods.DeleteAsync(PaymentEndpointSupport.Caller(user), paymentMethodId, ct)
                        ? Results.NoContent()
                        : Results.NotFound(new { statusCode = 404, message = "Saved card not found." })))
            .WithTags("PaymentEndpoints");
    }
}
