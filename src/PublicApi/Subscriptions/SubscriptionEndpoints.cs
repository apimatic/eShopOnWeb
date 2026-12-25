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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<SubscriptionPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        BillingEndpoint.RunAsync<SubscriptionPlansResponse>(HttpContext,
            async (billing, _, ct) => await billing.ListPlansAsync(ct), cancellationToken);
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDetails>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Enroll in a subscription plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(EnrollmentPending), StatusCodes.Status202Accepted)]
    public override Task<ActionResult<SubscriptionDetails>> HandleAsync([FromBody] SubscribeRequest request, CancellationToken cancellationToken = default) =>
        BillingEndpoint.RunAsync<SubscriptionDetails>(HttpContext, async (billing, shopper, ct) =>
        {
            var result = await billing.EnrollAsync(shopper, request.PlanHandle, ct);
            if (result.Subscription is not null)
                return new ObjectResult(result.Subscription) { StatusCode = result.Created ? 201 : 200 };
            Response.Headers.RetryAfter = "5";
            return new AcceptedResult(null as string, new EnrollmentPending(request.PlanHandle));
        }, cancellationToken);
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MySubscriptionsEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List subscriptions for the authenticated shopper", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        BillingEndpoint.RunAsync<MySubscriptionsResponse>(HttpContext,
            async (billing, shopper, ct) => await billing.ListMineAsync(shopper.Id, ct), cancellationToken);
}

internal static class BillingEndpoint
{
    public static async Task<ActionResult<T>> RunAsync<T>(HttpContext http,
        Func<SubscriptionBilling, ApplicationUser, CancellationToken, Task<ActionResult<T>>> action, CancellationToken aborted)
    {
        var services = http.RequestServices;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var shopper = await services.GetRequiredService<UserManager<ApplicationUser>>().GetUserAsync(http.User);
            if (shopper is null) return Problem(http, 401, "Sign in again to access subscriptions.");
            if (!services.GetRequiredService<BillingMode>().IsEnabled) return Problem(http, 503, "Subscription billing is not configured.");
            return await action(services.GetRequiredService<SubscriptionBilling>(), shopper, deadline.Token);
        }
        catch (BillingFailure failure)
        {
            if (failure.Status >= 500) services.GetRequiredService<ILogger<SubscriptionBilling>>().LogWarning(
                "Billing request {TraceId} ended with status {Status}; upstream status: {UpstreamStatus}",
                http.TraceIdentifier, failure.Status, failure.UpstreamStatus);
            return Problem(http, failure.Status, failure.Message);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (aborted.IsCancellationRequested) throw;
            return Problem(http, 504, "The billing operation did not complete in time.");
        }
        catch (Exception ex)
        {
            services.GetRequiredService<ILogger<SubscriptionBilling>>().LogError(
                "Billing request {TraceId} failed ({ErrorType}).", http.TraceIdentifier, ex.GetType().Name);
            return Problem(http, 500, "The billing operation could not be completed.");
        }
    }

    private static ObjectResult Problem(HttpContext http, int status, string title)
    {
        var body = new ProblemDetails { Status = status, Title = title, Extensions = { ["traceId"] = http.TraceIdentifier } };
        return new ObjectResult(body) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }
}
