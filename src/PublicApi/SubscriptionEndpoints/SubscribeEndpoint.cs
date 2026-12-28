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

public class SubscribeRequest : BaseRequest
{
    public string? UserName { get; init; }
    public string? PlanHandle { get; init; }
}

/// <summary>Subscribes the caller to a plan (idempotent: repeats return the same subscription).</summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleBody body, ClaimsPrincipal user, ISubscriptionService service) =>
                await HandleAsync(new SubscribeRequest { UserName = SubscriptionEndpointSupport.CallerName(user), PlanHandle = body.PlanHandle }, service))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service)
    {
        if (request.UserName is null) return Results.Unauthorized();
        try
        {
            var sub = await service.SubscribeAsync(request.UserName, request.PlanHandle ?? string.Empty, CancellationToken.None);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId(), sub));
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }
}
