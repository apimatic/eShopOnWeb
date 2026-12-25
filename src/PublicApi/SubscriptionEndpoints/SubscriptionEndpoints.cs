using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<PlanList>
{
    [HttpGet("api/subscription-plans")]
    public override Task<ActionResult<PlanList>> HandleAsync(CancellationToken cancellationToken = default) =>
        BillingEndpoint.RunAsync<PlanList>(HttpContext,
            async (billing, _, ct) => new OkObjectResult(await billing.GetPlansAsync(ct)), cancellationToken);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<Enrollment>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(Enrollment), 201)]
    [ProducesResponseType(typeof(Enrollment), 202)]
    public override Task<ActionResult<Enrollment>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default) =>
        BillingEndpoint.RunAsync<Enrollment>(HttpContext, async (billing, user, ct) =>
        {
            var (response, status) = await billing.SubscribeAsync(user.Id, user.Email, request?.PlanHandle, ct);
            if (status == 202) HttpContext.Response.Headers.RetryAfter = "2";
            if (status is 201 or 202) HttpContext.Response.Headers.Location = "/api/my-subscriptions";
            return new ObjectResult(response) { StatusCode = status };
        }, cancellationToken);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class MySubscriptionsEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<SubscriptionList>
{
    [HttpGet("api/my-subscriptions")]
    public override Task<ActionResult<SubscriptionList>> HandleAsync(CancellationToken cancellationToken = default) =>
        BillingEndpoint.RunAsync<SubscriptionList>(HttpContext,
            async (billing, user, ct) => new OkObjectResult(await billing.GetSubscriptionsAsync(user.Id, ct)), cancellationToken);
}

internal static class BillingEndpoint
{
    public static async Task<ActionResult<T>> RunAsync<T>(HttpContext context,
        Func<SubscriptionBilling, ApplicationUser, CancellationToken, Task<ActionResult>> work, CancellationToken requestAborted)
    {
        context.Response.Headers.CacheControl = "no-store";
        var services = context.RequestServices;
        var subjects = context.User.FindAll(ClaimTypes.NameIdentifier).Take(2).ToArray();
        if (subjects.Length != 1 || string.IsNullOrWhiteSpace(subjects[0].Value)) return new UnauthorizedResult();

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var users = (UserManager<ApplicationUser>)services.GetService(typeof(UserManager<ApplicationUser>))!;
            var user = await users.FindByIdAsync(subjects[0].Value);
            if (user is null) return new UnauthorizedResult();
            var env = (IHostEnvironment)services.GetService(typeof(IHostEnvironment))!;
            if (!env.IsDevelopment() && user.NormalizedUserName is "DEMOUSER@MICROSOFT.COM" or "ADMIN@MICROSOFT.COM")
                return new StatusCodeResult(403);
            var billing = (SubscriptionBilling)services.GetService(typeof(SubscriptionBilling))!;
            return await work(billing, user, budget.Token);
        }
        catch (BillingRequestException e) { return Problem(e.Status, e.Message); }
        catch (ProviderFailure e)
        {
            if (e.Timeout) return Problem(504, "The billing provider timed out.");
            if (e.Status is 429 or 503) return Problem(503, "The billing provider is temporarily unavailable.");
            if (e.Status == 422 && e.Operation == "CreateSubscription")
                return Problem(422, "The billing provider could not enroll you in this plan.");
            return Problem(502, "The billing provider could not complete the request.");
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested) { return new EmptyResult(); }
        catch (OperationCanceledException) when (budget.IsCancellationRequested) { return Problem(504, "The billing request timed out."); }
        catch (Exception e)
        {
            var logger = (ILogger<SubscriptionBilling>)services.GetService(typeof(ILogger<SubscriptionBilling>))!;
            logger.LogError("Subscription billing request failed with {FailureKind} (trace {Trace})",
                e.GetType().Name, context.TraceIdentifier);
            return Problem(500, "Subscription billing could not complete the request.");
        }
    }

    private static ObjectResult Problem(int status, string title) => new(new ProblemDetails { Status = status, Title = title })
    {
        StatusCode = status,
        ContentTypes = { "application/problem+json" }
    };
}
