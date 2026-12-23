using System.Collections.Generic;
using System.Security.Claims;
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

public class MySubscriptionsResponse : BaseResponse
{
    public required IReadOnlyList<SubscriptionDetails> Subscriptions { get; init; }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class MySubscriptionsEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List the signed-in shopper's subscriptions", OperationId = "subscriptions.mine",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var shopper = await users.FindShopperAsync(User);
        if (shopper == null)
            return Unauthorized();

        return new MySubscriptionsResponse
        {
            Subscriptions = await billing.ListSubscriptionsAsync(shopper.Id, cancellationToken)
        };
    }
}

internal static class ShopperIdentity
{
    internal static Task<ApplicationUser?> FindShopperAsync(this UserManager<ApplicationUser> users, ClaimsPrincipal principal)
    {
        // Earlier PublicApi tokens carried just the username. Never fall back to a
        // possibly reassigned username if a token already identifies a user by ID.
        if (users.GetUserId(principal) == null && principal.Identity?.Name is string name)
            return users.FindByNameAsync(name);

        return users.GetUserAsync(principal);
    }
}
