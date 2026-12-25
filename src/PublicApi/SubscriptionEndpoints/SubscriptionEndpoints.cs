using System;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(Policy = "SubscriptionShopper")]
[MaxioProblems]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ListSubscriptionPlansEndpoint(ISubscriptionBilling billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<SubscriptionPlanDto[]>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<SubscriptionPlanDto[]>> HandleAsync(CancellationToken cancellationToken = default) =>
        Ok(await billing.ListPlansAsync(cancellationToken));
}

[ApiController]
[Authorize(Policy = "SubscriptionShopper")]
[MaxioProblems]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDto>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribe to a plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(SubscriptionDto), 201)]
    [ProducesResponseType(typeof(SubscriptionDto), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 409)]
    public override async Task<ActionResult<SubscriptionDto>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
            return Unauthorized();

        var (subscription, created) = await billing.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        return created ? StatusCode(201, subscription) : Ok(subscription);
    }
}

[Authorize(Policy = "SubscriptionShopper")]
[MaxioProblems]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ListMySubscriptionsEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<SubscriptionDto[]>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List the signed-in shopper's subscriptions", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<SubscriptionDto[]>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
            return Unauthorized();

        return Ok(await billing.ListSubscriptionsAsync(user.Id, cancellationToken));
    }
}

// Translate only known provider failures, without returning Maxio payloads or credentials.
[AttributeUsage(AttributeTargets.Class)]
internal sealed class MaxioProblemsAttribute : Attribute, IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not MaxioException ex)
            return;

        context.Result = new ObjectResult(new ProblemDetails { Status = ex.StatusCode, Title = ex.Message })
        {
            StatusCode = ex.StatusCode,
            ContentTypes = { "application/problem+json" }
        };
        context.ExceptionHandled = true;
    }
}
