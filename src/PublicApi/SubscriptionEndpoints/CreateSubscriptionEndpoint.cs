using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (see GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Optional billing first name; defaults to the e-mail local part when the customer is first created.</summary>
    public string? FirstName { get; set; }

    /// <summary>Optional billing last name; used only when the customer is first created.</summary>
    public string? LastName { get; set; }
}

/// <summary>
/// Subscribes the authenticated shopper to a plan. Idempotent: if the shopper already holds a live subscription to
/// the plan, it is returned with 200 and <c>alreadyInRequestedState: true</c>; a new subscription returns 201.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
             ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                var subscriber = await SubscriberResolver.ResolveAsync(user, userManager, request.FirstName, request.LastName);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }
                return await HandleAsync(request, subscriber, billing, cancellationToken);
            })
            .Produces<SubscriptionChangeResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionChangeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, Subscriber subscriber,
        ISubscriptionBillingService billing, CancellationToken cancellationToken)
    {
        var response = new SubscriptionChangeResponse(request.CorrelationId());
        var outcome = await billing.SubscribeAsync(subscriber, request.PlanHandle ?? string.Empty, cancellationToken);
        response.Subscription = SubscriptionDto.From(outcome.Subscription);
        response.AlreadyInRequestedState = outcome.AlreadyInRequestedState;

        return outcome.AlreadyInRequestedState
            ? Results.Ok(response)
            : Results.Created("api/my-subscriptions", response);
    }
}
