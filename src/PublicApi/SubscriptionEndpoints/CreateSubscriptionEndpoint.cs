using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan.
///
/// Idempotent: the Maxio customer is matched by reference (the username) and is only
/// created when missing; if the user already holds a non-canceled subscription to the
/// requested plan, that subscription is returned (200) instead of creating a duplicate
/// (201). Concurrent duplicate requests are serialized per user.
///
/// The caller's identity comes exclusively from the JWT — eShopOnWeb usernames are
/// email addresses, so the username doubles as the Maxio customer email.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request,
                   ISubscriptionBillingService billingService,
                   ClaimsPrincipal user) =>
            {
                return await HandleAsync(request, billingService, user);
            })
           .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
           .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request,
        ISubscriptionBillingService billingService,
        ClaimsPrincipal user)
    {
        var username = CurrentUser.GetUsername(user);
        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        try
        {
            var outcome = await billingService.SubscribeAsync(new SubscribeRequest(username, username, request.PlanHandle));

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = SubscriptionDto.FromMaxio(outcome.Subscription),
                WasNewlyCreated = outcome.WasNewlyCreated
            };

            return outcome.WasNewlyCreated
                ? Results.Created($"api/subscriptions/{outcome.Subscription.Id}", response)
                : Results.Ok(response);
        }
        catch (MaxioPlanNotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
    }
}