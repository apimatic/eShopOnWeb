using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class MySubscriptionsEndpoint : EndpointBaseAsync
    .WithoutRequest
    .WithActionResult<MySubscriptionsResponse>
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SubscriptionBillingService _billing;

    public MySubscriptionsEndpoint(
        UserManager<ApplicationUser> userManager,
        SubscriptionBillingService billing)
    {
        _userManager = userManager;
        _billing = billing;
    }

    [HttpGet("api/my-subscriptions")]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Unauthorized();
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
        {
            return Unauthorized();
        }

        try
        {
            return Ok(await _billing.ListMySubscriptionsAsync(user, cancellationToken));
        }
        catch (SubscriptionBillingException exception)
        {
            return StatusCode(exception.StatusCode,
                new ProblemDetails { Status = exception.StatusCode, Title = exception.Message });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout,
                new ProblemDetails { Status = StatusCodes.Status504GatewayTimeout, Title = "Maxio timed out." });
        }
    }
}
