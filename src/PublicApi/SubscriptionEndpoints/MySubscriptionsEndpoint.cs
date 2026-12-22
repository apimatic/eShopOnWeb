using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using AutoMapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated user's subscriptions.
/// </summary>
[Authorize]
public class MySubscriptionsEndpoint : EndpointBaseAsync
    .WithRequest<MySubscriptionsRequest>
    .WithActionResult<MySubscriptionsResponse>
{
    private readonly IMaxioSubscriptionService _subscriptionService;
    private readonly IMapper _mapper;

    public MySubscriptionsEndpoint(IMaxioSubscriptionService subscriptionService, IMapper mapper)
    {
        _subscriptionService = subscriptionService;
        _mapper = mapper;
    }

    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(
        Summary = "Lists the authenticated user's subscriptions",
        Description = "Returns all Maxio subscriptions belonging to the authenticated user, most recent first.",
        OperationId = "my-subscriptions.list",
        Tags = new[] { "SubscriptionEndpoints" })
    ]
    // [FromQuery]: Ardalis binds request objects from the body by default, which makes GET
    // requests without a body fail with 415/400. This request carries no parameters.
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync([FromQuery] MySubscriptionsRequest request,
        CancellationToken cancellationToken = default)
    {
        var response = new MySubscriptionsResponse(request.CorrelationId());

        var userName = MaxioCustomerInfoFactory.GetUserName(User);
        if (userName is null)
        {
            return Unauthorized();
        }

        var customerReference = MaxioCustomerInfoFactory.BuildReference(userName);
        var subscriptions = await _subscriptionService.GetSubscriptionsAsync(customerReference, cancellationToken);
        response.Subscriptions.AddRange(subscriptions.Select(_mapper.Map<SubscriptionDto>));

        return response;
    }
}