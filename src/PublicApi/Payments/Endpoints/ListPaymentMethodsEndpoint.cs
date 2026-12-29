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

/// <summary>Lists the caller's saved cards</summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentMethodService svc, ILogger<ListPaymentMethodsEndpoint> log) =>
                await PaymentEndpoint.Run(log, async () =>
                {
                    var (m, cut) = await svc.ListAsync(PaymentEndpoint.UserOf(user)); return Results.Ok(new { paymentMethods = m, truncated = cut });
                }))
            .WithTags("PaymentEndpoints");
    }
}
