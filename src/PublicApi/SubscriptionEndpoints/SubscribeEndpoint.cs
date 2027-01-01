using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the caller to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                await HandleAsync(request, user, service, ct))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct)
    {
        var (subscription, created) = await service.SubscribeAsync(
            CallerIdentity.Username(user), request.PlanHandle, request.FirstName, request.LastName, ct);
        return created
            ? Results.Created($"api/my-subscriptions#{subscription.SubscriptionId}", subscription)
            : Results.Ok(subscription);
    }
}

public class SubscribeRequest : BaseRequest
{
    public string PlanHandle { get; set; } = "";
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}
