using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan.
/// </summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscriptionCreateEndpoint : EndpointBaseAsync
    .WithRequest<CreateSubscriptionRequest>
    .WithActionResult<CreateSubscriptionResponse>
{
    private readonly ISubscriptionService _subscriptionService;
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriptionCreateEndpoint(ISubscriptionService subscriptionService, UserManager<ApplicationUser> userManager)
    {
        _subscriptionService = subscriptionService;
        _userManager = userManager;
    }

    [HttpPost("api/subscriptions")]
    [SwaggerOperation(
        Summary = "Subscribes the authenticated user to a plan",
        Description = "Ensures a Maxio customer exists for the caller and enrolls them in the requested plan. " +
                      "Idempotent: repeating the request returns the existing subscription instead of creating another.",
        OperationId = "subscriptions.create",
        Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<CreateSubscriptionResponse>> HandleAsync(CreateSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return BadRequest();
        }

        var user = await SubscriptionUserResolver.ResolveAsync(User, _userManager, cancellationToken);
        if (user is null)
        {
            return Unauthorized();
        }

        var response = new CreateSubscriptionResponse(request.CorrelationId());

        try
        {
            response.Subscription = await _subscriptionService.SubscribeAsync(
                user.Id,
                user.Email ?? user.UserName ?? string.Empty,
                request.PlanHandle,
                cancellationToken);

            return response;
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return NotFound();
        }
        catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return NotFound();
        }
        catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.UnprocessableEntity ||
                                           ex.StatusCode == (int)HttpStatusCode.BadRequest)
        {
            return BadRequest();
        }
        catch (MaxioApiException)
        {
            return StatusCode((int)HttpStatusCode.BadGateway);
        }
    }
}