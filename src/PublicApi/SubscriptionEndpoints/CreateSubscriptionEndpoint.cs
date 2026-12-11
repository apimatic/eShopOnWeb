using System;
using System.Security.Claims;
using System.Text.RegularExpressions;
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

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (one returned by GET api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    /// <summary>True when this request created the subscription; false when the caller was already subscribed to the plan.</summary>
    public bool Created { get; set; }

    public SubscriptionDto Subscription { get; set; } = new();
}

/// <summary>
/// Subscribe the authenticated shopper to a plan. Idempotent per (shopper, plan): repeating the request —
/// double-click, retry, second tab — returns the same subscription (200) instead of creating another (201).
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    private static readonly Regex HandlePattern = new("^[A-Za-z0-9][A-Za-z0-9_.-]{0,254}$", RegexOptions.CultureInvariant);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager,
             ISubscriptionBillingService billing, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, user, userManager, billing, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ClaimsPrincipal user,
        UserManager<ApplicationUser> userManager, ISubscriptionBillingService billing, CancellationToken cancellationToken)
    {
        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle) || !HandlePattern.IsMatch(planHandle))
        {
            var error = new ErrorDetails { StatusCode = StatusCodes.Status400BadRequest, Message = "planHandle is required and must be a plan handle." };
            return Results.Text(error.ToString(), "application/json", statusCode: StatusCodes.Status400BadRequest);
        }

        var customer = await Subscriber.ResolveAsync(user, userManager);
        if (customer is null)
        {
            return Results.Unauthorized();
        }

        var result = await billing.SubscribeAsync(customer, planHandle, cancellationToken);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Created = result.Created,
            Subscription = SubscriptionDto.From(result.Subscription),
        };

        return result.Created
            ? Results.Created($"api/my-subscriptions/{response.Subscription.Id}", response)
            : Results.Ok(response);
    }
}
