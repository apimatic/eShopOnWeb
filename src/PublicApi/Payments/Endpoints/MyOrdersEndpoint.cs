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

/// <summary>Lists the caller's orders with their payment state</summary>
public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PaymentService svc, ILogger<MyOrdersEndpoint> log) =>
                await PaymentEndpoint.Run(log, async () =>
                {
                    return Results.Ok(new { orders = await svc.MyOrdersAsync(PaymentEndpoint.UserOf(user)) });
                }))
            .WithTags("PaymentEndpoints");
    }
}
