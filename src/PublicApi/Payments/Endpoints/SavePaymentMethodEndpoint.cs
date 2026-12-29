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

/// <summary>Saves a card for the signed-in shopper</summary>
public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest body, ClaimsPrincipal user, PaymentMethodService svc, ILogger<SavePaymentMethodEndpoint> log) =>
                await PaymentEndpoint.Run(log, async () =>
                {
                    var m = await svc.SaveAsync(PaymentEndpoint.UserOf(user), body); return Results.Json(new { paymentMethodId = m.PaymentMethodId, paymentMethod = m }, statusCode: 201);
                }))
            .WithTags("PaymentEndpoints");
    }
}
