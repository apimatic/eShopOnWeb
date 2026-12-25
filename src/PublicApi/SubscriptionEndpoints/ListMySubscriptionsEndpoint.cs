using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(Policy = BillingResponseFilter.ShopperPolicy)]
[ServiceFilter(typeof(BillingResponseFilter))]
public sealed class ListMySubscriptionsEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<IReadOnlyList<ShopperSubscription>>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "Lists the current shopper's subscriptions", OperationId = "subscriptions.listMine", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<IReadOnlyList<ShopperSubscription>>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        return Ok(await billing.ListSubscriptionsAsync(user.Id, cancellationToken));
    }
}
