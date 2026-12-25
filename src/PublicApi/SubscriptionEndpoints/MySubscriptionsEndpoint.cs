using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[SubscriptionBillingErrors]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MySubscriptionsEndpoint(UserManager<ApplicationUser> users, ISubscriptionBilling billing)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "Lists the authenticated shopper's subscriptions", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
            return Forbid(JwtBearerDefaults.AuthenticationScheme);

        return Ok(new MySubscriptionsResponse(await billing.GetMySubscriptionsAsync(user.Id, cancellationToken)));
    }
}
