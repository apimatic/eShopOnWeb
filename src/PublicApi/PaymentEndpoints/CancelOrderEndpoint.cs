using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Operator: cancels before fulfilment and releases the held funds.</summary>
public class CancelOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/cancel",
            [Authorize(Roles = ApiResults.Admins, AuthenticationSchemes = ApiResults.Scheme)] (int orderId, PaymentService svc) =>
                ApiResults.Run(async () => Results.Ok(await svc.CancelAsync(orderId))))
            .WithTags("PaymentEndpoints");
    }
}
