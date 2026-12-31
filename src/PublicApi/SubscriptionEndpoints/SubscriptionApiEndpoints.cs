using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionPlansEndpoint : EndpointBaseAsync
    .WithoutRequest.WithActionResult<IReadOnlyList<SubscriptionPlan>>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", OperationId = "subscriptions.plans",
        Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<IReadOnlyList<SubscriptionPlan>>> HandleAsync(CancellationToken cancellationToken = default) =>
        SubscriptionApi.RunAsync<IReadOnlyList<SubscriptionPlan>>(HttpContext, async (billing, ct) =>
            Ok(await billing.ListPlansAsync(ct)), cancellationToken);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscriptionSummary>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(SubscriptionSummary), StatusCodes.Status201Created)]
    [SwaggerOperation(Summary = "Subscribe to a plan", OperationId = "subscriptions.create",
        Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<SubscriptionSummary>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default) =>
        SubscriptionApi.RunAsync<SubscriptionSummary>(HttpContext, async (billing, ct) =>
        {
            var user = await SubscriptionApi.FindShopperAsync(HttpContext);
            if (user is null)
            {
                return Unauthorized();
            }

            var (subscription, created) = await billing.SubscribeAsync(user, request?.PlanHandle, ct);
            return StatusCode(created ? StatusCodes.Status201Created : StatusCodes.Status200OK, subscription);
        }, cancellationToken);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class MySubscriptionsEndpoint : EndpointBaseAsync
    .WithoutRequest.WithActionResult<IReadOnlyList<SubscriptionSummary>>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List the signed-in shopper's subscriptions", OperationId = "subscriptions.mine",
        Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<IReadOnlyList<SubscriptionSummary>>> HandleAsync(CancellationToken cancellationToken = default) =>
        SubscriptionApi.RunAsync<IReadOnlyList<SubscriptionSummary>>(HttpContext, async (billing, ct) =>
        {
            var user = await SubscriptionApi.FindShopperAsync(HttpContext);
            if (user is null)
            {
                return Unauthorized();
            }

            return Ok(await billing.ListMySubscriptionsAsync(user, ct));
        }, cancellationToken);
}

internal static class SubscriptionApi
{
    public static async Task<ApplicationUser?> FindShopperAsync(HttpContext context)
    {
        var user = await context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>().GetUserAsync(context.User);
        if (user?.UserName is AppIdentityDbContextSeed.DemoUserName or AppIdentityDbContextSeed.DemoAdminName &&
            !context.RequestServices.GetRequiredService<IHostEnvironment>().IsDevelopment())
        {
            return null;
        }

        return user;
    }

    public static async Task<ActionResult<T>> RunAsync<T>(HttpContext context,
        Func<SubscriptionBilling, CancellationToken, Task<ActionResult<T>>> action, CancellationToken requestAborted)
    {
        context.Response.Headers.CacheControl = "no-store";
        var services = context.RequestServices;
        if (!services.GetRequiredService<IOptions<MaxioSettings>>().Value.IsConfigured)
        {
            return Problem(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        var logger = services.GetRequiredService<ILogger<SubscriptionBilling>>();
        try
        {
            return await action(services.GetRequiredService<SubscriptionBilling>(), budget.Token);
        }
        catch (BillingRequestException ex)
        {
            if (ex.StatusCode == StatusCodes.Status503ServiceUnavailable)
            {
                context.Response.Headers.RetryAfter = "2";
            }

            return Problem(ex.StatusCode, ex.Message);
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            logger.LogWarning("Subscription API request {TraceId} expired.", context.TraceIdentifier);
            return Problem(StatusCodes.Status504GatewayTimeout, "The billing request timed out.");
        }
        catch (SdkTimeoutException)
        {
            logger.LogWarning("Maxio timed out for subscription API request {TraceId}.", context.TraceIdentifier);
            return Problem(StatusCodes.Status504GatewayTimeout, "The billing provider timed out.");
        }
        catch (SdkException ex)
        {
            logger.LogWarning("Maxio request {TraceId} failed with {Failure} and status {Status}.",
                context.TraceIdentifier, ex.GetType().Name, (ex as ApiException)?.StatusCode);
            return Problem(StatusCodes.Status502BadGateway, "The billing provider could not complete the request.");
        }
        catch (DbUpdateException ex)
        {
            logger.LogError("Subscription API request {TraceId} could not persist a billing claim. Failure {Failure}.",
                context.TraceIdentifier, ex.InnerException?.GetType().Name);
            return Problem(StatusCodes.Status503ServiceUnavailable, "Subscription billing is temporarily unavailable.");
        }
    }

    private static ObjectResult Problem(int status, string title) => new(new ProblemDetails { Status = status, Title = title })
    {
        StatusCode = status,
        ContentTypes = { "application/problem+json" }
    };
}
