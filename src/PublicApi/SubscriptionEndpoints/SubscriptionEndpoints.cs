using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscriptionPlanListEndpoint(SubscriptionBilling billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<IReadOnlyList<SubscriptionPlan>>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", OperationId = "subscriptions.plans", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<IReadOnlyList<SubscriptionPlan>>> HandleAsync(CancellationToken cancellationToken = default) =>
        BillingResults.ExecuteAsync<IReadOnlyList<SubscriptionPlan>>(this, async ct => Ok(await billing.GetPlansAsync(ct)), cancellationToken);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscribeEndpoint(SubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDetails>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status200OK)]
    [SwaggerOperation(Summary = "Subscribe to a plan", OperationId = "subscriptions.subscribe", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<SubscriptionDetails>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default) => BillingResults.ExecuteAsync<SubscriptionDetails>(this, async ct =>
    {
        var user = await users.GetUserAsync(User);
        if (user is null) return Unauthorized();
        var result = await billing.SubscribeAsync(user.Id, user.Email, request?.PlanHandle, ct);
        return result.Created ? StatusCode(StatusCodes.Status201Created, result.Subscription) : Ok(result.Subscription);
    }, cancellationToken);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MySubscriptionsEndpoint(SubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<IReadOnlyList<SubscriptionDetails>>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List the caller's subscriptions", OperationId = "subscriptions.mine", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<IReadOnlyList<SubscriptionDetails>>> HandleAsync(CancellationToken cancellationToken = default) =>
        BillingResults.ExecuteAsync<IReadOnlyList<SubscriptionDetails>>(this, async ct =>
        {
            var user = await users.GetUserAsync(User);
            if (user is null) return Unauthorized();
            return Ok(await billing.GetSubscriptionsAsync(user.Id, ct));
        }, cancellationToken);
}

internal static class BillingResults
{
    public static async Task<ActionResult<T>> ExecuteAsync<T>(ControllerBase endpoint,
        Func<CancellationToken, Task<ActionResult<T>>> handler, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return await handler(timeout.Token);
        }
        catch (BillingException ex)
        {
            return endpoint.Problem(statusCode: ex.StatusCode, detail: ex.Message);
        }
        catch (MaxioResponseException ex)
        {
            var status = ex.UpstreamStatus is HttpStatusCode.TooManyRequests or HttpStatusCode.Conflict || (int)ex.UpstreamStatus >= 500
                ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status502BadGateway;
            return endpoint.Problem(statusCode: status, detail: "The billing service could not complete the request.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return endpoint.Problem(statusCode: StatusCodes.Status504GatewayTimeout, detail: "The billing service timed out. Try again later.");
        }
    }
}
