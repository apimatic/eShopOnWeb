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

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class MySubscriptionsEndpoint : EndpointBaseAsync.WithoutRequest
    .WithActionResult<IReadOnlyList<SubscriptionDto>>
{
    private readonly UserManager<ApplicationUser> _users;
    private readonly SubscriptionService _subscriptions;

    public MySubscriptionsEndpoint(UserManager<ApplicationUser> users, SubscriptionService subscriptions)
    {
        _users = users;
        _subscriptions = subscriptions;
    }

    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "Lists the signed-in shopper's subscriptions", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionDto>>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        var user = await _users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        return Ok(await _subscriptions.ListSubscriptionsAsync(user.Id, cancellationToken));
    }
}
