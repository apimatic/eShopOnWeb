using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Payments.Endpoints;

/// <summary>Removes a saved card</summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, PaymentMethodService svc, ILogger<DeletePaymentMethodEndpoint> log) =>
                await PaymentEndpoint.Run(log, async () =>
                {
                    await svc.DeleteAsync(PaymentEndpoint.UserOf(user), paymentMethodId); return Results.Ok(new { paymentMethodId, deleted = true });
                }))
            .WithTags("PaymentEndpoints");
    }
}
