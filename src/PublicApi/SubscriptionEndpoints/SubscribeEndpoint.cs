using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : SubscriptionRequestBase
{
    /// <summary>Handle of the plan to subscribe to (one of <c>GET api/subscription-plans</c>).</summary>
    public string? PlanHandle { get; set; }

    [JsonIgnore]
    public string Email { get; set; } = string.Empty;
}

/// <summary>
/// Subscribes the calling shopper to a plan. Idempotent: if they already hold a live subscription to that plan
/// it is returned with 200 and nothing is created; a new subscription answers 201.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, HttpContext httpContext, UserManager<ApplicationUser> userManager, ISubscriptionBillingService billing) =>
            {
                var userName = httpContext.User.Identity?.Name;
                var user = string.IsNullOrWhiteSpace(userName) ? null : await userManager.FindByNameAsync(userName);
                if (user is null)
                    return Results.Unauthorized();

                request.UserName = user.UserName ?? userName!;
                request.Email = string.IsNullOrWhiteSpace(user.Email) ? request.UserName : user.Email;
                request.RequestAborted = httpContext.RequestAborted;
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionChangeResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionChangeResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionBillingService billing)
    {
        var outcome = await billing.SubscribeAsync(
            new BillingCustomer(request.UserName, request.Email), request.PlanHandle ?? string.Empty, request.RequestAborted);

        var response = new SubscriptionChangeResponse(request.CorrelationId())
        {
            Subscription = SubscriptionDto.From(outcome.Subscription),
            Changed = outcome.Changed,
        };

        return outcome.Changed
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }
}
