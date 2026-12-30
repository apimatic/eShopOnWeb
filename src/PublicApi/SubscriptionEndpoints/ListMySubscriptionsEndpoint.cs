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

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class ListMySubscriptionsEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<ListMySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [ResponseCache(NoStore = true)]
    [SwaggerOperation(Summary = "List the signed-in shopper's subscriptions", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ListMySubscriptionsResponse>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        var shopper = await users.GetUserAsync(User);
        if (shopper == null)
        {
            return Unauthorized();
        }

        return new ListMySubscriptionsResponse
        {
            Subscriptions = await billing.ListSubscriptionsAsync(shopper.Id, cancellationToken)
        };
    }
}
