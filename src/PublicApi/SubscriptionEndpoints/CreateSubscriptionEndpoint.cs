using System;
using System.Security.Claims;
using System.Threading;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to, as returned by GET api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Alias of <see cref="PlanHandle"/>.</summary>
    public string? ProductHandle { get; set; }

    public string? ResolvedPlanHandle =>
        !string.IsNullOrWhiteSpace(PlanHandle) ? PlanHandle!.Trim()
        : !string.IsNullOrWhiteSpace(ProductHandle) ? ProductHandle!.Trim()
        : null;
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    public SubscriptionDto? Subscription { get; set; }
}

/// <summary>
/// Subscribe the authenticated user to a plan (idempotent: repeats return the same subscription)
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ISubscriptionBilling billing, ClaimsPrincipal user,
                UserManager<ApplicationUser> userManager, CancellationToken ct) =>
            {
                return await HandleAsync(request, billing, user, userManager, ct);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBilling billing,
        ClaimsPrincipal user, UserManager<ApplicationUser> userManager)
        => HandleAsync(request, billing, user, userManager, CancellationToken.None);

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBilling billing,
        ClaimsPrincipal user, UserManager<ApplicationUser> userManager, CancellationToken ct)
    {
        var planHandle = request?.ResolvedPlanHandle;
        if (planHandle is null)
            return Results.BadRequest(new { statusCode = 400, message = "planHandle is required." });

        var userName = user.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(userName))
            return Results.Unauthorized();

        var appUser = await userManager.FindByNameAsync(userName);
        if (appUser is null)
            return Results.Unauthorized();

        var subscription = await billing.SubscribeAsync(userName, appUser.Email ?? userName, planHandle, ct);
        var response = new CreateSubscriptionResponse(request!.CorrelationId()) { Subscription = subscription };
        return Results.Created("api/my-subscriptions", response);
    }
}
