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

public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, ISubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                var username = httpContext.User.FindFirst(ClaimTypes.Name)?.Value ?? httpContext.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(username))
                {
                    return Results.Unauthorized();
                }

                var request = new MySubscriptionsRequest { UserIdentity = username };
                return await HandleAsync(request, subscriptionService, cancellationToken);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        MySubscriptionsRequest request,
        ISubscriptionService subscriptionService,
        CancellationToken cancellationToken)
    {
        var result = await subscriptionService.GetMySubscriptionsAsync(request.UserIdentity, cancellationToken);
        var response = new MySubscriptionsResponse(request.CorrelationId());
        response.Subscriptions.AddRange(result.Subscriptions);
        response.Truncated = result.Truncated;
        return Results.Ok(response);
    }
}
