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
public class MySubscriptionsEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    private readonly ISubscriptionBilling _billing;
    private readonly UserManager<ApplicationUser> _users;

    public MySubscriptionsEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users)
    {
        _billing = billing;
        _users = users;
    }

    [HttpGet("api/my-subscriptions")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [SwaggerOperation(Summary = "List the signed-in shopper's subscriptions", OperationId = "subscriptions.mine",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await _users.GetUserAsync(User);
        if (user == null)
            return Unauthorized();

        return new MySubscriptionsResponse
        {
            Subscriptions = await _billing.GetSubscriptionsAsync(user.Id, cancellationToken)
        };
    }
}

public class MySubscriptionsResponse : BaseResponse
{
    public required IReadOnlyList<ShopperSubscription> Subscriptions { get; init; }
}
