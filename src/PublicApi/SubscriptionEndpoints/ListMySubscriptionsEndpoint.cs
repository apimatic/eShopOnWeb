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

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class ListMySubscriptionsEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<ListMySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List my subscriptions", OperationId = "subscriptions.mine", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ListMySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user == null) return Unauthorized();
        return new ListMySubscriptionsResponse { Subscriptions = await billing.ListAsync(user.Id, cancellationToken) };
    }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public required IReadOnlyList<ShopperSubscription> Subscriptions { get; init; }
}
