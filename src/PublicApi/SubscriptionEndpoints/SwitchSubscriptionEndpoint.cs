using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionRequest : BaseRequest
{
    [FromRoute] public long SubscriptionId { get; set; }

    /// <summary>Handle of the plan to move to.</summary>
    [FromBody] public SwitchBody? Body { get; set; }

    public class SwitchBody
    {
        [Required] public string? PlanHandle { get; set; }
    }
}

/// <summary>Moves one of the caller's subscriptions to another plan</summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SwitchSubscriptionEndpoint : EndpointBaseAsync
    .WithRequest<SwitchSubscriptionRequest>
    .WithActionResult<SubscriptionResponse>
{
    private readonly ISubscriptionService _subscriptions;
    private readonly UserManager<ApplicationUser> _users;

    public SwitchSubscriptionEndpoint(ISubscriptionService subscriptions, UserManager<ApplicationUser> users)
    {
        _subscriptions = subscriptions;
        _users = users;
    }

    [HttpPost("api/subscriptions/{subscriptionId}/switch")]
    [SwaggerOperation(Summary = "Switches a subscription to another plan", OperationId = "subscriptions.switch", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<SubscriptionResponse>> HandleAsync(SwitchSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        var plan = request.Body?.PlanHandle;
        if (string.IsNullOrWhiteSpace(plan)) return BadRequest(new { message = "planHandle is required." });
        var who = await SubscriptionEndpointSupport.ResolveAsync(User, _users);
        if (who is null) return Unauthorized();
        try
        {
            var sub = await _subscriptions.SwitchPlanAsync(who, request.SubscriptionId, plan.Trim(), cancellationToken);
            return new SubscriptionResponse(request.CorrelationId()) { Subscription = SubscriptionDto.From(sub) };
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }
}
