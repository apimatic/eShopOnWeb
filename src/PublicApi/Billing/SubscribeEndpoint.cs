using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class SubscribeEndpoint : EndpointBaseAsync
    .WithRequest<SubscribeRequest>
    .WithActionResult<SubscriptionSummary>
{
    private readonly IMaxioBillingService _billingService;
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscribeEndpoint(
        IMaxioBillingService billingService,
        UserManager<ApplicationUser> userManager)
    {
        _billingService = billingService;
        _userManager = userManager;
    }

    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    [HttpPost("api/subscriptions")]
    public override async Task<ActionResult<SubscriptionSummary>> HandleAsync(
        SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return BadRequest(new { message = "ProductHandle is required." });
        }

        var user = await AuthenticatedUserResolver.ResolveAsync(User, _userManager);
        if (user is null)
        {
            return Unauthorized();
        }

        var result = await _billingService.SubscribeAsync(user, request.ProductHandle, cancellationToken);
        return result.IsPending
            ? Accepted(result.Subscription)
            : Ok(result.Subscription);
    }
}
