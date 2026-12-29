using System;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest { }

/// <summary>
/// Lists the signed-in shopper's subscriptions
/// </summary>
[Authorize(AuthenticationSchemes = SubscriptionEndpointHelper.AUTH_SCHEME)]
public class MySubscriptionsEndpoint : EndpointBaseAsync
    .WithRequest<ListMySubscriptionsRequest>
    .WithActionResult<SubscriptionListResponse>
{
    private readonly ISubscriptionService _service;

    public MySubscriptionsEndpoint(ISubscriptionService service) => _service = service;

    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(
        Summary = "Lists my subscriptions",
        Description = "Lists the caller's subscriptions with plan, price, state and next billing date",
        OperationId = "subscriptions.mine",
        Tags = new[] { "SubscriptionEndpoints" })
    ]
    public override Task<ActionResult<SubscriptionListResponse>> HandleAsync(
        [FromRoute] ListMySubscriptionsRequest request, CancellationToken cancellationToken = default) =>
        SubscriptionEndpointHelper.Run(this, async userName =>
            new SubscriptionListResponse(request.CorrelationId())
            {
                Subscriptions = await _service.GetMySubscriptionsAsync(userName, cancellationToken)
            });
}
