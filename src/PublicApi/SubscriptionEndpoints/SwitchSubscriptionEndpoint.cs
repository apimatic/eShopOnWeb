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

public class SwitchSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to move to.</summary>
    public string? PlanHandle { get; set; }
    internal int SubscriptionId { get; set; }
    internal string UserName { get; set; } = string.Empty;
}

/// <summary>Moves one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest? body, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var request = body ?? new SwitchSubscriptionRequest();
                request.SubscriptionId = subscriptionId;
                request.UserName = SubscriptionCaller.UserName(user);
                return await HandleAsync(request, service, ct);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, CancellationToken.None);

    public async Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService service, CancellationToken ct)
    {
        var sub = await service.SwitchAsync(request.UserName, request.SubscriptionId, request.PlanHandle, ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
    }
}
