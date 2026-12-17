using System;
using System.Linq;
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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionBillingService billingService, ILogger<MySubscriptionsEndpoint> logger, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(user, userManager, billingService, logger, cancellationToken);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionBilling");
    }

    private static async Task<IResult> HandleAsync(
        ClaimsPrincipal user,
        UserManager<ApplicationUser> userManager,
        ISubscriptionBillingService billingService,
        ILogger<MySubscriptionsEndpoint> logger,
        CancellationToken cancellationToken)
    {
        var correlationId = Guid.NewGuid();
        var appUser = await SubscriptionEndpointHelpers.ResolveUserAsync(user, userManager);
        if (appUser is null)
        {
            return SubscriptionEndpointHelpers.UnauthorizedUser(correlationId);
        }

        try
        {
            var subscriptions = await billingService.GetMySubscriptionsAsync(appUser.Id, correlationId, cancellationToken);
            var response = new MySubscriptionsResponse(correlationId)
            {
                Subscriptions = subscriptions.Select(MapSubscription).ToList()
            };
            return Results.Ok(response);
        }
        catch (SubscriptionBillingException ex)
        {
            return SubscriptionEndpointHelpers.Error(ex, correlationId, logger);
        }
    }

    private static SubscriptionDto MapSubscription(SubscriptionDetails details)
    {
        return new SubscriptionDto
        {
            Id = details.Id,
            PlanHandle = details.PlanHandle,
            PlanName = details.PlanName,
            PriceInCents = details.PriceInCents,
            Price = details.Price,
            State = details.State,
            NextBillingAt = details.NextBillingAt
        };
    }
}
