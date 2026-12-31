using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.Billing;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListSubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<ListSubscriptionPlansResponse>
{
    private readonly SubscriptionService _subscriptions;

    public ListSubscriptionPlansEndpoint(SubscriptionService subscriptions) => _subscriptions = subscriptions;

    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List plans available for signup", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<ListSubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        new ListSubscriptionPlansResponse(await _subscriptions.ListPlansAsync(cancellationToken));
}
