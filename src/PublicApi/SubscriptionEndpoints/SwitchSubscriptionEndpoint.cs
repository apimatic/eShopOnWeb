using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest? request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync(subscriptionId, request ?? new SwitchSubscriptionRequest(), user, service, ct))
            .Produces<SubscriptionView>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user,
        ISubscriptionService service, CancellationToken ct)
    {
        var name = SubscriptionResults.UserName(user);
        if (name is null) return Results.Unauthorized();
        try
        {
            return Results.Ok(await service.SwitchAsync(name, subscriptionId, request.PlanHandle ?? string.Empty, ct));
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionResults.From(ex);
        }
    }
}
