using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated caller to a plan. Ensures a Maxio customer exists for the
/// caller (idempotent) and enrolls them; if the caller is already enrolled in the plan,
/// the existing subscription is returned instead of creating a duplicate.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext httpContext, SubscribeRequest request, ISubscriptionBillingService subscriptionBillingService) =>
            {
                var callerIdentity = SubscriptionCallerIdentity.GetCallerIdentity(httpContext.User);
                if (callerIdentity is null)
                {
                    return Results.Unauthorized();
                }

                request.CallerIdentity = callerIdentity;
                return await HandleAsync(request, subscriptionBillingService);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints")
            .WithName("Subscribe")
            .WithSummary("Subscribes the authenticated caller to a plan.")
            .WithDescription("Creates the caller's Maxio customer if needed and enrolls them in the requested plan. " +
                             "Idempotent: an existing non-terminal subscription to the plan is returned instead of a duplicate.");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionBillingService subscriptionBillingService)
    {
        var response = new SubscribeResponse(request.CorrelationId());

        var subscription = await subscriptionBillingService.SubscribeAsync(
            request.CallerIdentity!,
            request.ProductHandle);

        response.Subscription = subscription.ToDto();

        return Results.Created("/api/my-subscriptions", response);
    }
}