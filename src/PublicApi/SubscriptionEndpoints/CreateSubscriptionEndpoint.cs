using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan (idempotent: a repeat returns the existing subscription)
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, HttpContext http, ISubscriptionService subscriptions,
                UserManager<ApplicationUser> userManager, CancellationToken ct) =>
            {
                var userName = http.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();

                var user = await userManager.FindByNameAsync(userName);
                var email = user?.Email;
                if (string.IsNullOrWhiteSpace(email) && userName.Contains('@')) email = userName;
                if (string.IsNullOrWhiteSpace(email))
                    return Results.BadRequest(new { statusCode = 400, message = "The account has no email address to bill." });

                try
                {
                    var sub = await subscriptions.SubscribeAsync(new SubscriberIdentity(userName, email), request.PlanHandle ?? string.Empty, ct);
                    return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = sub });
                }
                catch (SubscriptionException ex)
                {
                    return SubscriptionResults.From(ex);
                }
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
