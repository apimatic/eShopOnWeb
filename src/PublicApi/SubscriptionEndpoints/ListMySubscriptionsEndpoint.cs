using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListMySubscriptionsEndpoint : EndpointBaseAsync
    .WithoutRequest
    .WithActionResult<IReadOnlyList<SubscriptionDetails>>
{
    private readonly SubscriptionBilling _billing;
    private readonly UserManager<ApplicationUser> _users;

    public ListMySubscriptionsEndpoint(SubscriptionBilling billing, UserManager<ApplicationUser> users)
    {
        _billing = billing;
        _users = users;
    }

    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "Lists the current shopper's subscriptions", OperationId = "subscriptions.mine",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionDetails>>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        var user = await _users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        return Ok(await _billing.ListSubscriptionsAsync(user.Id, cancellationToken));
    }
}
