using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionsEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Repeated calls with the same plan are
/// idempotent: the existing Maxio subscription is returned rather than a duplicate created.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, HttpContext context,
                UserManager<ApplicationUser> userManager, ISubscriptionService subscriptionService) =>
            {
                var identity = await SubscriptionIdentity.ResolveAsync(context.User, userManager);
                request.UserKey = identity.Key;
                request.Email = identity.Email;
                request.CancellationToken = context.RequestAborted;
                return await HandleAsync(request, subscriptionService);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService subscriptionService)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());
        try
        {
            var result = await subscriptionService.SubscribeAsync(
                request.UserKey ?? throw new UnauthorizedAccessException("Missing user identity."),
                request.Email,
                request.PlanHandle ?? string.Empty,
                request.CancellationToken);

            response.Created = result.Created;
            response.Subscription = result.Subscription;
            return Results.Ok(response);
        }
        catch (Exception exception)
        {
            return SubscriptionErrorResult.From(exception);
        }
    }
}
