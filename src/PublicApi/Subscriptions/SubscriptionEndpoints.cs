using System;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest
{
    [Required, StringLength(255)] public string PlanHandle { get; init; } = "";
    [StringLength(100), MinLength(1)] public string? FirstName { get; init; }
    [StringLength(100), MinLength(1)] public string? LastName { get; init; }
}

[Authorize(AuthenticationSchemes = SubscriptionAuthentication.Scheme)]
public sealed class SubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<SubscriptionPlanList>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<SubscriptionPlanList>> HandleAsync(CancellationToken cancellationToken = default) =>
        BillingEndpoint.RunAsync<SubscriptionPlanList>(HttpContext, async (billing, _, ct) => Ok(await billing.ListPlansAsync(ct)), cancellationToken);
}

[Authorize(AuthenticationSchemes = SubscriptionAuthentication.Scheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CreateSubscriptionEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDetails>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscriptionDetails), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(SubscriptionPending), StatusCodes.Status202Accepted)]
    [SwaggerOperation(Summary = "Subscribe the authenticated shopper", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<SubscriptionDetails>> HandleAsync([FromBody] SubscribeRequest request, CancellationToken cancellationToken = default) =>
        BillingEndpoint.RunAsync<SubscriptionDetails>(HttpContext, async (billing, shopper, ct) =>
        {
            var result = await billing.SubscribeAsync(shopper.Id, shopper.Email, request, ct);
            const string account = "/api/my-subscriptions";
            if (result.Pending is not null)
            {
                Response.Headers.RetryAfter = "5";
                return Accepted(account, result.Pending);
            }
            return result.Created ? Created(account, result.Details) : Ok(result.Details);
        }, cancellationToken);
}

[Authorize(AuthenticationSchemes = SubscriptionAuthentication.Scheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MySubscriptionsEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<SubscriptionAccount>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List the authenticated shopper's subscriptions", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<SubscriptionAccount>> HandleAsync(CancellationToken cancellationToken = default) =>
        BillingEndpoint.RunAsync<SubscriptionAccount>(HttpContext, async (billing, shopper, ct) => Ok(await billing.ListAccountAsync(shopper.Id, ct)), cancellationToken);
}

internal static class BillingEndpoint
{
    public static async Task<ActionResult<T>> RunAsync<T>(HttpContext context,
        Func<SubscriptionBilling, ApplicationUser, CancellationToken, Task<ActionResult<T>>> run, CancellationToken requestAborted)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var shopper = await context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>().GetUserAsync(context.User);
            if (shopper is null) return new UnauthorizedResult();
            return await run(context.RequestServices.GetRequiredService<SubscriptionBilling>(), shopper, budget.Token);
        }
        catch (BillingException ex) { return Problem(ex.Status, ex.Message); }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        { return Problem(504, "The billing request exceeded its time budget."); }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested) { return new EmptyResult(); }
        catch (Exception ex)
        {
            context.RequestServices.GetRequiredService<ILogger<SubscriptionPlansEndpoint>>()
                .LogError("Billing request {TraceId} failed ({Failure}).", context.TraceIdentifier, ex.GetType().Name);
            // Do not pass a billing exception to the legacy middleware, which returns raw exception messages.
            return Problem(500, "Billing could not complete the request.");
        }
    }

    private static ObjectResult Problem(int status, string title) => new(new ProblemDetails { Status = status, Title = title })
    { StatusCode = status, ContentTypes = { "application/problem+json" } };
}
