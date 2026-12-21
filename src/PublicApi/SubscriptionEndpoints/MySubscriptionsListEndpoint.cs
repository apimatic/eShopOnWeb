using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Billing;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the Maxio subscriptions belonging to the JWT-authenticated shopper.
/// </summary>
public class MySubscriptionsListEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsListEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService subscriptionService) =>
                await HandleAsync(subscriptionService))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute(
                "Lists the current user's subscriptions",
                "Resolves the Maxio customer from the token's user identity and lists their subscriptions."));
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService)
    {
        var httpContext = _httpContextAccessor.HttpContext
                          ?? throw new UnauthorizedAccessException("No HTTP context is available.");
        var identity = SubscriptionIdentityResolver.Resolve(httpContext.User);

        var subscriptions = await subscriptionService.GetSubscriptionsAsync(identity, httpContext.RequestAborted);
        var response = new ListMySubscriptionsResponse
        {
            Subscriptions = subscriptions.Select(SubscriptionDtoMapper.Map).ToList()
        };

        return Results.Ok(response);
    }
}
