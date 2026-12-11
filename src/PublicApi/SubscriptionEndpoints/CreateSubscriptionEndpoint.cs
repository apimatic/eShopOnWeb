using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Idempotent: repeating the call returns the same subscription.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest? request, ClaimsPrincipal principal, UserManager<ApplicationUser> users, ISubscriptionService service) =>
                await HandleAsync(request ?? new CreateSubscriptionRequest(), principal, users, service))
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, ISubscriptionService service)
    {
        var user = await SubscriptionEndpointSupport.ResolveUserAsync(principal, users);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
            return user is null
                ? Results.Unauthorized()
                : SubscriptionEndpointSupport.Error(StatusCodes.Status422UnprocessableEntity, "The user has no email address.");

        try
        {
            var sub = await service.SubscribeAsync(user.Id, user.Email, request.PlanHandle);
            return Results.Ok(new CreateSubscriptionResponse(request.CorrelationId()) { Subscription = sub });
        }
        catch (SubscriptionServiceException ex)
        {
            return SubscriptionEndpointSupport.Map(ex);
        }
    }
}
