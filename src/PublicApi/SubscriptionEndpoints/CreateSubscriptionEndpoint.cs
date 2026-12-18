using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class CreateSubscriptionEndpoint : EndpointBaseAsync
    .WithRequest<CreateSubscriptionRequest>
    .WithActionResult<CreateSubscriptionResponse>
{
    private readonly ISubscriptionBillingService _billingService;
    private readonly UserManager<ApplicationUser> _userManager;

    public CreateSubscriptionEndpoint(
        ISubscriptionBillingService billingService,
        UserManager<ApplicationUser> userManager)
    {
        _billingService = billingService;
        _userManager = userManager;
    }

    [HttpPost("api/subscriptions")]
    [SwaggerOperation(
        Summary = "Subscribes the current user to a plan",
        Description = "Ensures a Maxio customer exists for the authenticated user and creates a subscription to the requested plan. Repeated requests are idempotent.",
        OperationId = "subscription.create",
        Tags = new[] { "SubscriptionEndpoints" })
    ]
    public override async Task<ActionResult<CreateSubscriptionResponse>> HandleAsync(
        [FromBody] CreateSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        var planHandle = request.ResolvePlanHandle();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return BadRequest(new { message = "planHandle is required." });
        }

        var user = await SubscriptionEndpointHelpers.ResolveUserAsync(User, _userManager);
        if (user is null)
        {
            return Unauthorized();
        }

        var idempotencyKey = HttpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
        var result = await _billingService.SubscribeAsync(user, planHandle, idempotencyKey, cancellationToken);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = SubscriptionDto.FromModel(result.Subscription),
            Created = result.Created,
            Message = result.Created ? "Subscription created." : "Existing subscription returned."
        };

        if (result.Created)
        {
            return Created($"api/subscriptions/{result.Subscription.Id}", response);
        }

        return Ok(response);
    }
}
