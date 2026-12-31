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
public sealed class SubscriptionPlansEndpoint : EndpointBaseAsync
    .WithoutRequest
    .WithActionResult<SubscriptionPlansResponse>
{
    private readonly SubscriptionBillingService _billing;

    public SubscriptionPlansEndpoint(SubscriptionBillingService billing)
    {
        _billing = billing;
    }

    [HttpGet("api/subscription-plans")]
    public override async Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _billing.ListPlansAsync(cancellationToken));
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
