using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Operator: marks the order fulfilled and captures the held funds.</summary>
public class FulfilOrderEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId}/fulfil",
            [Authorize(Roles = ApiResults.Admins, AuthenticationSchemes = ApiResults.Scheme)] (int orderId, PaymentService svc) =>
                ApiResults.Run(async () => Results.Ok(await svc.FulfilAsync(orderId))))
            .WithTags("PaymentEndpoints");
    }
}
