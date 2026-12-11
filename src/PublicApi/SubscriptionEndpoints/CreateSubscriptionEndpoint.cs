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
/// Subscribes the authenticated user to a plan. Idempotent: repeats converge on the same subscription.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, HttpContext http, ISubscriptionService service) =>
                await HandleAsync(request, http, service))
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext http, ISubscriptionService service)
    {
        var response = new SubscribeResponse(request.CorrelationId());
        var user = SubscriptionEndpointSupport.UserName(http.User);
        if (user is null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            return SubscriptionEndpointSupport.Failure(http,
                new SubscriptionException(400, "planHandle is required."), response.CorrelationId());

        try
        {
            var (subscription, created) = await service.SubscribeAsync(user, request.PlanHandle.Trim());
            response.Subscription = subscription;
            response.Created = created;
            return created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointSupport.Failure(http, ex, response.CorrelationId());
        }
    }
}
