using System;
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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscribes the JWT's user to a plan. Safe to retry: an existing subscription for the
/// same user and plan is returned instead of creating a second one.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> userManager, ISubscriptionService subscriptions) =>
            {
                IResult result;
                var identity = await SubscriptionIdentity.ResolveAsync(principal, userManager);
                if (identity is null)
                {
                    result = Results.Unauthorized();
                }
                else if (string.IsNullOrWhiteSpace(request.PlanHandle))
                {
                    result = Results.BadRequest(new { error = "PlanHandle is required." });
                }
                else
                {
                    try
                    {
                        var authenticatedRequest = new CreateSubscriptionRequest(
                            request.PlanHandle.Trim(), identity.Id, identity.Email);
                        result = await HandleAsync(authenticatedRequest, subscriptions);
                    }
                    catch (Exception ex)
                    {
                        result = SubscriptionEndpointErrors.Map(ex);
                    }
                }

                return result;
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService subscriptions)
    {
        var result = await subscriptions.SubscribeAsync(request.UserId, request.Email, request.PlanHandle);
        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = result.Subscription,
            Created = result.Created
        };

        return result.Created
            ? Results.Created($"/api/subscriptions/{result.Subscription.Id}", response)
            : Results.Ok(response);
    }
}
