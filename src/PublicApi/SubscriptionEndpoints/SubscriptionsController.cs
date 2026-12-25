using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[ApiController]
[Route("api")]
[Tags("SubscriptionEndpoints")]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscriptionsController(UserManager<ApplicationUser> users, ISubscriptionBilling billing,
    ILogger<SubscriptionsController> logger) : ControllerBase
{
    [HttpGet("subscription-plans")]
    [ProducesResponseType(typeof(IReadOnlyList<SubscriptionPlan>), StatusCodes.Status200OK)]
    public Task<IActionResult> ListPlans(CancellationToken ct) =>
        ForShopperAsync(_ => billing.ListPlansAsync(ct));

    [HttpPost("subscriptions")]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ShopperSubscription), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public Task<IActionResult> Subscribe(SubscribeRequest request, CancellationToken ct) =>
        ForShopperAsync(user => billing.SubscribeAsync(user, request, ct));

    [HttpGet("my-subscriptions")]
    [ProducesResponseType(typeof(IReadOnlyList<ShopperSubscription>), StatusCodes.Status200OK)]
    public Task<IActionResult> ListMine(CancellationToken ct) =>
        ForShopperAsync(user => billing.ListMineAsync(user, ct));

    private async Task<IActionResult> ForShopperAsync<T>(Func<ApplicationUser, Task<T>> action)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        try
        {
            var result = await action(user);
            return result is ShopperSubscription { State: "pending" }
                ? Accepted("/api/my-subscriptions", result)
                : Ok(result);
        }
        catch (SignupException ex)
        {
            return Problem(statusCode: ex.StatusCode, title: ex.Message);
        }
        catch (MaxioException ex)
        {
            logger.LogWarning("Maxio billing call failed. Upstream status: {MaxioStatus}", (int?)ex.UpstreamStatus);
            return ex.IsUnavailable
                ? Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Subscription billing is temporarily unavailable.")
                : Problem(statusCode: StatusCodes.Status502BadGateway, title: "The billing provider returned an unexpected response.");
        }
    }
}
