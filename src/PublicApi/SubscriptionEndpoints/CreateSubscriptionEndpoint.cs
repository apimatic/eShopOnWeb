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

/// <summary>Body of POST api/subscriptions. PlanHandle falls back to Maxio:DefaultPlanHandle when omitted.</summary>
public class CreateSubscriptionRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Subscribes the caller to a plan (idempotent per user + plan)
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest? request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync(request ?? new CreateSubscriptionRequest(), user, service, ct))
            .Produces<SubscriptionView>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ClaimsPrincipal user,
        ISubscriptionService service, CancellationToken ct)
    {
        var name = SubscriptionResults.UserName(user);
        if (name is null) return Results.Unauthorized();
        try
        {
            return Results.Ok(await service.SubscribeAsync(name, request.PlanHandle, ct));
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionResults.From(ex);
        }
    }
}
