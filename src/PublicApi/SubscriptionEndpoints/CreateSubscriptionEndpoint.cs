using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Idempotent: repeating the call never creates a second
/// Maxio customer or subscription.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest? request, HttpContext http, ISubscriptionService subscriptions,
                UserManager<ApplicationUser> userManager) =>
            {
                request ??= new CreateSubscriptionRequest();
                var userKey = SubscriptionEndpointSupport.GetUserKey(http.User);
                if (userKey is null) return Results.Unauthorized();

                var user = await userManager.FindByNameAsync(http.User.Identity!.Name!);
                if (user is null) return Results.Unauthorized();

                var email = user.Email ?? user.UserName ?? userKey;
                var at = email.IndexOf('@');
                var local = at > 0 ? email[..at] : email;
                var identity = new SubscriberIdentity(
                    userKey,
                    email,
                    string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                    "Shopper");

                try
                {
                    var result = await subscriptions.SubscribeAsync(identity, request.PlanHandle, http.RequestAborted);
                    var response = new CreateSubscriptionResponse(request.CorrelationId())
                    {
                        Subscription = SubscriptionEndpointSupport.ToDto(result.Subscription),
                        AlreadySubscribed = result.AlreadySubscribed
                    };
                    return result.AlreadySubscribed
                        ? Results.Ok(response)
                        : Results.Created("api/my-subscriptions", response);
                }
                catch (SubscriptionException ex)
                {
                    return SubscriptionEndpointSupport.ToResult(ex);
                }
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
