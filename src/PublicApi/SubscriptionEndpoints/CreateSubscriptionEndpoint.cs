using System;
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
/// Enrolls the authenticated shopper in a subscription plan. Repeated calls for
/// the same user and plan return the existing Maxio subscription instead of
/// creating a duplicate.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService, ISubscriptionUserAccessor>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, ISubscriptionService subscriptionService,
                ISubscriptionUserAccessor userAccessor) =>
                await HandleAsync(request, subscriptionService, userAccessor))
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionService subscriptionService,
        ISubscriptionUserAccessor userAccessor)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { Error = "planHandle is required." });
        }

        var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? default;
        var user = await userAccessor.GetCurrentUserAsync(cancellationToken);
        var subscription = await subscriptionService.SubscribeAsync(user, request.PlanHandle.Trim(), cancellationToken);

        var response = new CreateSubscriptionResponse(Guid.NewGuid()) { Subscription = subscription };
        return Results.Ok(response);
    }
}
