using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated user's subscriptions (plan, price, state and next billing date),
/// as recorded in Maxio.
/// </summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class ListMySubscriptionsEndpoint : EndpointBaseAsync
    .WithoutRequest
    .WithActionResult<ListMySubscriptionsResponse>
{
    private readonly ISubscriptionBillingService _subscriptionBillingService;

    public ListMySubscriptionsEndpoint(ISubscriptionBillingService subscriptionBillingService)
    {
        _subscriptionBillingService = subscriptionBillingService;
    }

    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(
        Summary = "Lists the authenticated user's subscriptions",
        Description = "Returns the caller's subscriptions from Maxio, including plan, price, state and next billing date. " +
                      "Returns an empty list when the user has never subscribed.",
        OperationId = "subscription.listMine",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ListMySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var response = new ListMySubscriptionsResponse();

        var userName = User.GetUserName();
        if (userName is null)
        {
            return Unauthorized();
        }

        var subscriptions = await _subscriptionBillingService.GetMySubscriptionsAsync(userName, cancellationToken);

        foreach (var subscription in subscriptions)
        {
            response.Subscriptions.Add(subscription.ToDto());
        }

        return response;
    }
}