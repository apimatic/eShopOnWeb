using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the authenticated shopper's subscriptions in Maxio.</summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MySubscriptionListRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService subscriptionService) =>
            {
                if (!SubscriptionUser.TryGetKey(user, out var userKey))
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new MySubscriptionListRequest(userKey), subscriptionService);
            })
            .Produces<MySubscriptionListResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Lists my subscriptions",
                Description = "Returns all Maxio subscriptions associated with the authenticated shopper.",
                OperationId = "subscription.listMine"
            });
    }

    public async Task<IResult> HandleAsync(MySubscriptionListRequest request, ISubscriptionService subscriptionService)
    {
        var response = new MySubscriptionListResponse(request.CorrelationId());
        var subscriptions = await subscriptionService.GetMySubscriptionsAsync(request.UserKey, default);
        response.Subscriptions.AddRange(subscriptions);
        return Results.Ok(response);
    }
}
