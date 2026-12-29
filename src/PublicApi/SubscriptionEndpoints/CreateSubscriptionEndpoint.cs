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

public class PlanHandleBody
{
    public string? PlanHandle { get; set; }
}

/// <summary>Subscribes the caller to a plan. Repeating the call returns the existing subscription.</summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, UserSubscriptionRequest, ISubscriptionService, SubscriberResolver>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleBody body, ClaimsPrincipal user, ISubscriptionService service, SubscriberResolver resolver, CancellationToken ct) =>
                await HandleAsync(new UserSubscriptionRequest { User = user, CancellationToken = ct, PlanHandle = body?.PlanHandle }, service, resolver))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(UserSubscriptionRequest request, ISubscriptionService service, SubscriberResolver resolver)
    {
        try
        {
            var who = await resolver.ResolveAsync(request.User);
            var sub = await service.SubscribeAsync(who, request.PlanHandle ?? "");
            return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionResults.Problem(ex);
        }
    }
}
