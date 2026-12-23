using System.Linq;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class ListMySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ListMySubscriptionsEndpoint(
        UserManager<ApplicationUser> userManager,
        IHttpContextAccessor httpContextAccessor)
    {
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (
                ISubscriptionBillingService billingService,
                CancellationToken cancellationToken) =>
            {
                return await HandleAsync(billingService, cancellationToken);
            })
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
            })
            .WithTags("SubscriptionEndpoints")
            .Produces<ListMySubscriptionsResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway);
    }

    public Task<IResult> HandleAsync(ISubscriptionBillingService billingService)
    {
        return HandleAsync(billingService, CancellationToken.None);
    }

    private Task<IResult> HandleAsync(ISubscriptionBillingService billingService, CancellationToken cancellationToken)
    {
        var context = _httpContextAccessor.HttpContext;
        return HandleAsync(
            context?.User,
            _userManager,
            billingService,
            context?.RequestAborted ?? cancellationToken);
    }

    private static async Task<IResult> HandleAsync(
        ClaimsPrincipal? principal,
        UserManager<ApplicationUser> userManager,
        ISubscriptionBillingService billingService,
        CancellationToken cancellationToken)
    {
        var username = principal?.FindFirst(ClaimTypes.Name)?.Value;
        var user = string.IsNullOrWhiteSpace(username)
            ? null
            : await userManager.FindByNameAsync(username);
        if (user is null || string.IsNullOrWhiteSpace(user.Id))
        {
            return Results.Unauthorized();
        }

        var subscriptions = await billingService.GetSubscriptionsAsync(user.Id, cancellationToken);
        return Results.Ok(new ListMySubscriptionsResponse(subscriptions.Select(subscription => new BillingSubscriptionDto(
                subscription.Id,
                subscription.PlanHandle,
                subscription.PlanName,
                subscription.PriceInCents,
                subscription.Currency,
                subscription.Interval,
                subscription.IntervalUnit,
                subscription.State,
                subscription.NextBillingAt,
                subscription.CreatedAt)).ToArray()));
    }
}

public sealed record ListMySubscriptionsResponse(IReadOnlyList<BillingSubscriptionDto> Subscriptions);
