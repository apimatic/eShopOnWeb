using System.Security.Claims;
using System.Text.Json.Serialization;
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

public class SwitchSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    [JsonIgnore] public int SubscriptionId { get; set; }
    [JsonIgnore] public string? UserName { get; set; }
    [JsonIgnore] public CancellationToken Cancellation { get; set; }
}

/// <summary>
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                request.SubscriptionId = subscriptionId;
                request.UserName = SubscriptionEndpointSupport.UserName(user);
                request.Cancellation = ct;
                return await HandleAsync(request, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService service) =>
        SubscriptionEndpointSupport.Run(async () =>
        {
            if (request.UserName is null) return SubscriptionEndpointSupport.Unauthorized();
            var sub = await service.SwitchAsync(request.UserName, request.SubscriptionId, request.PlanHandle ?? "", request.Cancellation);
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        });
}
