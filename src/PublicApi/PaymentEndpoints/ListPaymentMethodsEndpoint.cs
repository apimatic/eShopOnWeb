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

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var ownerId = PaymentEndpointHelpers.GetUserName(user);
                if (string.IsNullOrWhiteSpace(ownerId))
                {
                    return Results.Unauthorized();
                }

                var methods = await paymentService.GetPaymentMethodsAsync(ownerId!, cancellationToken);
                var mapped = methods
                    .Select(PaymentEndpointHelpers.BuildPaymentMethodResponse)
                    .ToList();
                var response = new Dictionary<string, object?>
                {
                    ["paymentMethods"] = mapped,
                    ["items"] = mapped,
                    ["count"] = mapped.Count
                };
                return Results.Ok(response);
            })
            .WithTags("PaymentMethodEndpoints");
    }
}
