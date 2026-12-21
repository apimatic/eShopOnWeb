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
/// Lists the authenticated shopper's subscriptions with live state from Maxio.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, ISubscriptionService, ISubscriptionUserAccessor>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionListEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService subscriptionService, ISubscriptionUserAccessor userAccessor) =>
                await HandleAsync(subscriptionService, userAccessor))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService, ISubscriptionUserAccessor userAccessor)
    {
        var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? default;
        var user = await userAccessor.GetCurrentUserAsync(cancellationToken);
        var subscriptions = await subscriptionService.ListMySubscriptionsAsync(user, cancellationToken);

        var response = new ListMySubscriptionsResponse(Guid.NewGuid());
        response.Subscriptions.AddRange(subscriptions);
        return Results.Ok(response);
    }
}
