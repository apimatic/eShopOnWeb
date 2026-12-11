using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan (idempotent)
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ClaimsPrincipal, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, MaxioSubscriptionService service) =>
                await HandleAsync(request, user, service))
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ClaimsPrincipal user, MaxioSubscriptionService service)
    {
        var username = SubscriptionEndpointHelpers.UserName(user);
        if (username is null) return Results.Unauthorized();

        var response = new CreateSubscriptionResponse(request.CorrelationId());
        try
        {
            response.Subscription = await service.SubscribeAsync(username, request.PlanHandle);
            return Results.Ok(response);
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointHelpers.Failure(ex);
        }
    }
}
