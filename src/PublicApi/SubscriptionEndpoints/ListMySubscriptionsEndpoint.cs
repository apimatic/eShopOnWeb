using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ListMySubscriptionsEndpoint(MaxioBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<IReadOnlyList<SubscriptionDetails>>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "Lists subscriptions for the current shopper", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<IReadOnlyList<SubscriptionDetails>>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
            return Unauthorized();

        return Ok(await billing.GetSubscriptionsAsync(user.Id, cancellationToken));
    }
}
