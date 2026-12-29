using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(System.Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<SubscriptionPlan> Plans { get; set; } = new();
    /// <summary>True when the plan list was cut short and may be incomplete.</summary>
    public bool Truncated { get; set; }
}

/// <summary>Lists the subscription plans on offer</summary>
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscriptionPlansEndpoint : EndpointBaseAsync
    .WithoutRequest
    .WithActionResult<ListSubscriptionPlansResponse>
{
    private readonly ISubscriptionService _subscriptions;

    public SubscriptionPlansEndpoint(ISubscriptionService subscriptions) => _subscriptions = subscriptions;

    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "Lists subscription plans", OperationId = "subscriptions.plans", Tags = new[] { "SubscriptionEndpoints" })]
    public override async Task<ActionResult<ListSubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var list = await _subscriptions.ListPlansAsync(cancellationToken);
            return new ListSubscriptionPlansResponse(System.Guid.NewGuid()) { Plans = new(list.Plans), Truncated = list.Truncated };
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }
}
