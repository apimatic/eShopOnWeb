using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated user's subscriptions (Maxio Advanced Billing), read from the customer's
/// Maxio subscriptions and reflected back with plan, price, state and next-billing-date.
/// Uses the WithoutRequest shape: a GET carries no request body, and the subscriptions listed are
/// always the caller's own (resolved from the JWT) — no customer or subscription id is accepted.
/// </summary>
public class GetMySubscriptionsEndpoint : EndpointBaseAsync
    .WithoutRequest
    .WithActionResult<GetMySubscriptionsResponse>
{
    private readonly ISubscriptionBillingService _subscriptionBillingService;
    private readonly UserManager<ApplicationUser> _userManager;

    public GetMySubscriptionsEndpoint(ISubscriptionBillingService subscriptionBillingService,
        UserManager<ApplicationUser> userManager)
    {
        _subscriptionBillingService = subscriptionBillingService;
        _userManager = userManager;
    }

    [HttpGet("api/my-subscriptions")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    [SwaggerOperation(
        Summary = "Lists the authenticated user's subscriptions",
        Description = "Reads the caller's Maxio customer's subscriptions and returns plan, price, state and " +
                      "next-billing-date for each. Also settles any unknown-state claim rows it can match by reference.",
        OperationId = "subscriptions.my-list",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<GetMySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var response = new GetMySubscriptionsResponse();

        var userId = await SubscriptionUserResolver.ResolveUserIdAsync(User, _userManager);
        var subscriptions = await _subscriptionBillingService.MySubscriptionsAsync(userId, HttpContext.RequestAborted);

        foreach (var info in subscriptions)
        {
            response.Subscriptions.Add(UserSubscriptionDto.FromInfo(info));
        }

        return response;
    }
}