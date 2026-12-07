using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Switches one of the signed-in shopper subscriptions (cancelled ones included) to another plan
/// </summary>
public class SwitchSubscriptionPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, ClaimsPrincipal user,
                IMaxioBillingService billing, CancellationToken ct) =>
                await MaxioEndpointSupport.RunAsync(async () =>
                {
                    var name = MaxioEndpointSupport.CallerName(user);
                    if (string.IsNullOrEmpty(name))
                        return MaxioEndpointSupport.Fail(401, "The token does not identify a user.");
                    if (string.IsNullOrWhiteSpace(request.PlanHandle))
                        return MaxioEndpointSupport.Fail(400, "A plan handle is required.");
                    return Results.Ok(await billing.SwitchPlanAsync(name, subscriptionId, request.PlanHandle, ct));
                }))
            .Produces<SubscriptionDto>()
            .WithTags(MaxioEndpointSupport.Tag);
    }
}
