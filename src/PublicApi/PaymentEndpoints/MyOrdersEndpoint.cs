using System.Collections.Generic;
using System.Linq;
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

public class MyOrdersEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-orders",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var buyerId = PaymentEndpointHelpers.GetUserName(user);
                if (string.IsNullOrWhiteSpace(buyerId))
                {
                    return Results.Unauthorized();
                }

                var orders = await paymentService.GetMyOrdersAsync(buyerId!, cancellationToken);
                var mapped = orders
                    .Select(order => PaymentEndpointHelpers.BuildOrderResponse(order, paymentService.Currency))
                    .ToList();
                var response = new Dictionary<string, object?>
                {
                    ["orders"] = mapped,
                    ["items"] = mapped,
                    ["count"] = mapped.Count
                };
                return Results.Ok(response);
            })
            .WithTags("OrderPaymentEndpoints");
    }
}
