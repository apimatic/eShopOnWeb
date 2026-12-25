using System;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListSubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<SubscriptionPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(SubscriptionPlansResponse), StatusCodes.Status200OK)]
    public override async Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        await BillingEndpoint.ExecuteAsync(this, async service => Ok(await service.ListPlansAsync(cancellationToken)));
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscribeEndpoint(UserManager<ApplicationUser> users) : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDto>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Enroll in a subscription plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(SubscriptionDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(SubscriptionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(PendingSubscriptionResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public override async Task<ActionResult<SubscriptionDto>> HandleAsync(SubscribeRequest request, CancellationToken cancellationToken = default) =>
        await BillingEndpoint.ExecuteAsync(this, async service =>
        {
            var user = await users.GetUserAsync(User);
            if (user is null)
                return Unauthorized();

            var result = await service.SubscribeAsync(user, request.PlanHandle, cancellationToken);
            return result.Status switch
            {
                SignupStatus.Created => StatusCode(StatusCodes.Status201Created, result.Subscription),
                SignupStatus.Existing => Ok(result.Subscription),
                SignupStatus.Pending => StatusCode(StatusCodes.Status202Accepted, new PendingSubscriptionResponse(request.PlanHandle, "pending")),
                SignupStatus.Unavailable => Problem(statusCode: StatusCodes.Status404NotFound, title: "Subscription plan not available."),
                SignupStatus.MissingEmail => Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "An account email is required to subscribe."),
                _ => throw new InvalidOperationException("Unknown signup outcome.")
            };
        });
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListMySubscriptionsEndpoint(UserManager<ApplicationUser> users) : EndpointBaseAsync.WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List the current shopper's subscriptions", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(MySubscriptionsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        await BillingEndpoint.ExecuteAsync(this, async service =>
        {
            var user = await users.GetUserAsync(User);
            return user is null ? Unauthorized() : Ok(await service.ListSubscriptionsAsync(user, cancellationToken));
        });
}

internal static class BillingEndpoint
{
    public static async Task<ActionResult> ExecuteAsync(ControllerBase endpoint, Func<SubscriptionService, Task<ActionResult>> action)
    {
        endpoint.Response.Headers.CacheControl = "no-store";
        try
        {
            return await action(endpoint.HttpContext.RequestServices.GetRequiredService<SubscriptionService>());
        }
        catch (MaxioException ex)
        {
            return ex.Failure switch
            {
                MaxioFailure.NotConfigured => endpoint.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Subscription billing is not configured."),
                MaxioFailure.Timeout => endpoint.Problem(statusCode: StatusCodes.Status504GatewayTimeout, title: "The billing provider did not respond in time."),
                MaxioFailure.Rejected => endpoint.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "The billing provider rejected enrollment."),
                _ => endpoint.Problem(statusCode: StatusCodes.Status502BadGateway, title: "The billing provider could not complete the request.")
            };
        }
        catch (OperationCanceledException) when (endpoint.HttpContext.RequestAborted.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            endpoint.HttpContext.RequestServices.GetRequiredService<ILogger<SubscriptionService>>()
                .LogError(ex, "Subscription request failed");
            return endpoint.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "The subscription request could not be completed.");
        }
    }
}
