using System;
using System.Data.Common;
using System.Security.Claims;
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
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscriptionPlansEndpoint(ISubscriptionBilling billing) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<SubscriptionPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List available subscription plans", Tags = new[] { "Subscription" })]
    public override Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        BillingEndpoint.ExecuteAsync<SubscriptionPlansResponse>(HttpContext, cancellationToken,
            async token => Ok(await billing.ListPlansAsync(token)));
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class SubscribeEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDto>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribe to a plan", Tags = new[] { "Subscription" })]
    [ProducesResponseType(typeof(SubscriptionDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(SubscriptionDto), StatusCodes.Status200OK)]
    public override Task<ActionResult<SubscriptionDto>> HandleAsync(SubscribeRequest request, CancellationToken cancellationToken = default) =>
        // Finish an enrollment already in progress even if its HTTP caller disconnects.
        BillingEndpoint.ExecuteAsync<SubscriptionDto>(HttpContext, CancellationToken.None, async token =>
        {
            if (string.IsNullOrWhiteSpace(request?.PlanHandle) || request.PlanHandle.Length > 255)
            {
                return BadRequest(new ProblemDetails { Status = StatusCodes.Status400BadRequest, Title = "A plan handle is required." });
            }

            var shopper = await BillingEndpoint.FindShopperAsync(users, User);
            if (shopper is null)
            {
                return Unauthorized();
            }

            cancellationToken.ThrowIfCancellationRequested();
            var (subscription, created) = await billing.SubscribeAsync(shopper, request.PlanHandle, token);
            return created ? StatusCode(StatusCodes.Status201Created, subscription) : Ok(subscription);
        });
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class MySubscriptionsEndpoint(ISubscriptionBilling billing, UserManager<ApplicationUser> users) : EndpointBaseAsync
    .WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List the authenticated shopper's subscriptions", Tags = new[] { "Subscription" })]
    public override Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        BillingEndpoint.ExecuteAsync<MySubscriptionsResponse>(HttpContext, cancellationToken, async token =>
        {
            var shopper = await BillingEndpoint.FindShopperAsync(users, User);
            return shopper is null ? Unauthorized() : Ok(await billing.ListMineAsync(shopper, token));
        });
}

internal static class BillingEndpoint
{
    internal static async Task<ApplicationUser?> FindShopperAsync(UserManager<ApplicationUser> users, ClaimsPrincipal principal)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return userId is null ? null : await users.FindByIdAsync(userId);
    }

    internal static async Task<ActionResult<T>> ExecuteAsync<T>(
        HttpContext context, CancellationToken cancellationToken, Func<CancellationToken, Task<ActionResult<T>>> execute)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        try
        {
            return await execute(deadline.Token);
        }
        catch (BillingProblem problem)
        {
            if (problem.RetryAfterSeconds is int retry)
            {
                context.Response.Headers.RetryAfter = retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            return Problem(problem.Status, problem.Message);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return Problem(StatusCodes.Status504GatewayTimeout, "The billing request reached its time limit.");
        }
        catch (SdkException exception)
        {
            var status = (int?)(exception as ApiException)?.StatusCode;
            var logger = context.RequestServices.GetRequiredService<ILogger<SubscriptionBilling>>();
            logger.LogWarning("Billing endpoint {Path} returned {ErrorType} with upstream status {UpstreamStatus}. Trace {TraceId}.",
                context.Request.Path, exception.GetType().Name, status, context.TraceIdentifier);

            return exception switch
            {
                SdkTimeoutException => Problem(StatusCodes.Status504GatewayTimeout, "The billing provider did not respond in time."),
                _ when status is StatusCodes.Status429TooManyRequests or StatusCodes.Status503ServiceUnavailable =>
                    Problem(StatusCodes.Status503ServiceUnavailable, "The billing provider is temporarily unavailable."),
                _ => Problem(StatusCodes.Status502BadGateway, "The billing provider could not complete the request.")
            };
        }
        catch (Exception exception) when (exception is DbUpdateException or DbException)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<SubscriptionBilling>>();
            logger.LogError("Billing claim storage returned {ErrorType}. Trace {TraceId}.",
                exception.InnerException?.GetType().Name ?? exception.GetType().Name, context.TraceIdentifier);
            return Problem(StatusCodes.Status503ServiceUnavailable, "Billing confirmation is unavailable. Retry the same plan to check its status.");
        }
    }

    private static ObjectResult Problem(int status, string message) =>
        new(new ProblemDetails { Status = status, Title = message })
        {
            StatusCode = status,
            ContentTypes = { "application/problem+json" }
        };
}
