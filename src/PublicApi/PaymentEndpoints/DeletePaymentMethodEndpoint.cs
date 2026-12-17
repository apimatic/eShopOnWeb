using System.Collections.Generic;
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

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string paymentMethodId, ClaimsPrincipal user, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var ownerId = PaymentEndpointHelpers.GetUserName(user);
                if (string.IsNullOrWhiteSpace(ownerId))
                {
                    return Results.Unauthorized();
                }

                await paymentService.DeletePaymentMethodAsync(ownerId!, paymentMethodId, cancellationToken);
                return Results.Ok(new Dictionary<string, object?>
                {
                    ["paymentMethodId"] = paymentMethodId,
                    ["deleted"] = true
                });
            })
            .WithTags("PaymentMethodEndpoints");
    }
}
