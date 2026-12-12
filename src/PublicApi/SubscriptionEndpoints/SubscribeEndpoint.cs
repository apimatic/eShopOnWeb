using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the calling shopper to a plan. Idempotent per (shopper, plan): repeating the request —
/// a double-click, a retry, two tabs — returns the existing subscription (200) instead of creating a
/// second one (201 on first creation).
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ClaimsPrincipal, UserManager<ApplicationUser>>
{
    private readonly ISubscriptionBillingService _billing;
    private readonly ILogger<SubscribeEndpoint> _logger;

    public SubscribeEndpoint(ISubscriptionBillingService billing, ILogger<SubscribeEndpoint> logger)
    {
        _billing = billing;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager) =>
            {
                return await HandleAsync(request, user, userManager);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>()
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .Produces<SubscriptionErrorResponse>(StatusCodes.Status502BadGateway)
            .WithTags(SubscriptionResults.Tag);
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager)
    {
        var response = new SubscribeResponse(request.CorrelationId());

        var userName = SubscriptionResults.UserName(user);
        if (userName is null)
        {
            return Results.Unauthorized();
        }
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return SubscriptionResults.BadRequest("planHandle is required.", response.CorrelationId());
        }

        // Contact email for the billing customer; the billing identity itself is the user name.
        var appUser = await userManager.FindByNameAsync(userName);
        var email = string.IsNullOrWhiteSpace(appUser?.Email) ? userName : appUser!.Email!;

        try
        {
            // No cancellation token on purpose: a client hang-up must not abort a write in flight.
            var result = await _billing.SubscribeAsync(new BillingCustomer(userName, email), request.PlanHandle);

            response.Subscription = SubscriptionDto.From(result.Subscription);
            response.Created = result.Created;
            return result.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (SubscriptionBillingException ex)
        {
            return SubscriptionResults.Failure(ex, response.CorrelationId(), _logger);
        }
    }
}

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of a plan returned by <c>GET /api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }
}

public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(System.Guid correlationId) : base(correlationId)
    {
    }

    public SubscribeResponse()
    {
    }

    public SubscriptionDto? Subscription { get; set; }

    /// <summary>False when the shopper already held this plan and the existing subscription is returned.</summary>
    public bool Created { get; set; }
}
