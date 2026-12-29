using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Authorizes (holds) the order total with card details or a saved card.</summary>
public class PayOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/pay",
            [Authorize(AuthenticationSchemes = ApiResults.Scheme)] (int orderId, PayInput input, ClaimsPrincipal user, PaymentService svc) =>
                ApiResults.Run(async () => Results.Ok(await svc.PayAsync(ApiResults.Caller(user), orderId, input))))
            .WithTags("PaymentEndpoints");
    }
}
