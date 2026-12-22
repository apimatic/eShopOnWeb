using System;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using AutoMapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan.
/// </summary>
/// <remarks>
/// Ensures a Maxio customer exists for the caller (idempotently, keyed by the eShopOnWeb
/// user name) and creates the subscription. Repeating the call returns the existing open
/// subscription instead of creating a duplicate.
/// </remarks>
[Authorize]
public class CreateSubscriptionEndpoint : EndpointBaseAsync
    .WithRequest<CreateSubscriptionRequest>
    .WithActionResult<CreateSubscriptionResponse>
{
    private readonly IMaxioSubscriptionService _subscriptionService;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IMapper _mapper;

    public CreateSubscriptionEndpoint(
        IMaxioSubscriptionService subscriptionService,
        UserManager<ApplicationUser> userManager,
        IMapper mapper)
    {
        _subscriptionService = subscriptionService;
        _userManager = userManager;
        _mapper = mapper;
    }

    [HttpPost("api/subscriptions")]
    [SwaggerOperation(
        Summary = "Subscribes the authenticated user to a plan",
        Description = "Ensures a Maxio customer exists for the authenticated user, subscribes them to the requested plan, and returns the resulting subscription (plan, price, state, next billing date). Idempotent: repeating the call returns the existing subscription instead of creating a duplicate.",
        OperationId = "subscriptions.create",
        Tags = new[] { "SubscriptionEndpoints" })
    ]
    public override async Task<ActionResult<CreateSubscriptionResponse>> HandleAsync(CreateSubscriptionRequest request,
        CancellationToken cancellationToken = default)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var userName = MaxioCustomerInfoFactory.GetUserName(User);
        if (userName is null)
        {
            return Unauthorized();
        }

        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            // The token's principal no longer exists (e.g. after an in-memory database restart).
            return Unauthorized();
        }

        var customer = MaxioCustomerInfoFactory.Build(userName, user);
        var subscription = await _subscriptionService.SubscribeAsync(customer, request.PlanHandle, cancellationToken);

        response.Subscription = _mapper.Map<SubscriptionDto>(subscription);

        return response;
    }
}