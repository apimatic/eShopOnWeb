using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Idempotent per shopper and plan: repeating the
/// call (double-click, client retry) returns the existing subscription instead of creating another.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    private const int MaxHandleLength = 256;
    private const int MaxNameLength = 255;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
             SubscriptionService subscriptions, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, user, userManager, subscriptions, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<ErrorDetails>(StatusCodes.Status400BadRequest)
            .Produces<ErrorDetails>(StatusCodes.Status409Conflict)
            .Produces<ErrorDetails>(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ClaimsPrincipal user,
        UserManager<ApplicationUser> userManager, SubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        var userName = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle) || planHandle.Length > MaxHandleLength)
        {
            return BadRequest("planHandle is required (a handle from GET /api/subscription-plans).");
        }
        if (request.FirstName?.Length > MaxNameLength || request.LastName?.Length > MaxNameLength)
        {
            return BadRequest($"firstName and lastName must be at most {MaxNameLength} characters.");
        }

        // The caller's identity comes only from the token; the account record supplies the email.
        var account = await userManager.FindByNameAsync(userName);
        if (account is null)
        {
            return Results.Unauthorized();
        }

        var shopper = new Shopper(userName, account.Email ?? userName, request.FirstName, request.LastName);
        var result = await subscriptions.SubscribeAsync(shopper, planHandle, cancellationToken);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Created = result.Created,
            Subscription = result.Subscription.ToDto(result.Plan),
        };
        return result.Created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }

    private static IResult BadRequest(string message) =>
        Results.BadRequest(new ErrorDetails { StatusCode = StatusCodes.Status400BadRequest, Message = message });
}
