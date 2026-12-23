using System.Collections.Generic;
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

public record MySubscriptionsResponse(IReadOnlyList<Subscription> Subscriptions);

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class MySubscriptionsEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [ResponseCache(NoStore = true)]
    [SwaggerOperation(Summary = "Read the signed-in shopper's subscriptions", OperationId = "subscriptions.mine",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        var shopper = await users.GetUserAsync(User);
        if (shopper == null)
            return Unauthorized();

        return new MySubscriptionsResponse(await billing.ListAsync(shopper.Id, cancellationToken));
    }
}
