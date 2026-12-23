using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class MySubscriptionsEndpoint : EndpointBaseAsync
    .WithoutRequest.WithActionResult<IReadOnlyList<SubscriptionDetails>>
{
    private readonly SubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;

    public MySubscriptionsEndpoint(SubscriptionService subscriptions, UserManager<ApplicationUser> users)
    {
        _subscriptions = subscriptions;
        _users = users;
    }

    [HttpGet("api/my-subscriptions")]
    [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
    [SwaggerOperation(Summary = "Lists the signed-in shopper's subscriptions", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionDetails>>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await _users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        return Ok(await _subscriptions.ListSubscriptionsAsync(user.Id, cancellationToken));
    }
}
