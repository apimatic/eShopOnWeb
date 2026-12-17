using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists subscriptions for the current user
/// </summary>
public class GetMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (
                ISubscriptionService subscriptionService,
                IMapper mapper,
                UserManager<ApplicationUser> userManager,
                IHttpContextAccessor httpContextAccessor,
                CancellationToken cancellationToken) =>
                await HandleAsync(subscriptionService, mapper, userManager, httpContextAccessor, cancellationToken))
            .Produces<GetMySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    private static async Task<IResult> HandleAsync(
        ISubscriptionService subscriptionService,
        IMapper mapper,
        UserManager<ApplicationUser> userManager,
        IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken)
    {
        var userName = httpContextAccessor.HttpContext?.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        var applicationUser = await userManager.FindByNameAsync(userName);
        if (applicationUser is null)
        {
            return Results.Unauthorized();
        }

        var customerReference = BillingReferences.ForCustomer(applicationUser.UserName ?? userName);
        var subscriptions = await subscriptionService.GetSubscriptionsAsync(customerReference, cancellationToken);
        var response = new GetMySubscriptionsResponse
        {
            Subscriptions = new List<SubscriptionDto>(mapper.Map<IEnumerable<SubscriptionDto>>(subscriptions))
        };

        return Results.Ok(response);
    }
}
