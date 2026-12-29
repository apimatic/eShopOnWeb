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

/// <summary>Operator: cancels an unfulfilled order and releases the held funds</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/cancel",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int orderId, PaymentService svc, ILogger<CancelOrderEndpoint> log) =>
                await PaymentEndpoint.Run(log, async () =>
                {
                    var o = await svc.CancelAsync(orderId); return Results.Ok(new { orderId, order = o });
                }))
            .WithTags("PaymentEndpoints");
    }
}
