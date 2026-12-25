using System;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<SubscriptionPlans>
{
    [HttpGet("api/subscription-plans")]
    public override Task<ActionResult<SubscriptionPlans>> HandleAsync(CancellationToken cancellationToken = default) =>
        BillingHttp.RunAsync<SubscriptionPlans>(this, async (service, _, ct) => Ok(await service.ListPlansAsync(ct)), cancellationToken);
}

public sealed record SubscribeRequest([Required, StringLength(255)] string PlanHandle);

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<ShopperSubscription>
{
    [HttpPost("api/subscriptions")]
    [ProducesResponseType(typeof(ShopperSubscription), 201)]
    [ProducesResponseType(typeof(ShopperSubscription), 200)]
    [ProducesResponseType(typeof(PendingSubscription), 202)]
    public override Task<ActionResult<ShopperSubscription>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default) => BillingHttp.RunAsync<ShopperSubscription>(this, async (service, user, ct) =>
    {
        if (!MaxioGateway.ValidHandle(request.PlanHandle)) return BadRequest(new ProblemDetails
        {
            Status = 400, Title = "Supply a valid plan handle."
        });
        var result = await service.EnrollAsync(user, request.PlanHandle, ct);
        if (result.Subscription is null)
        {
            Response.Headers.RetryAfter = "5";
            return Accepted("/api/my-subscriptions", new PendingSubscription("pending", request.PlanHandle));
        }
        if (result.Created) return Created("/api/my-subscriptions", result.Subscription);
        return Ok(result.Subscription);
    }, cancellationToken);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MySubscriptionsEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<MySubscriptions>
{
    [HttpGet("api/my-subscriptions")]
    public override Task<ActionResult<MySubscriptions>> HandleAsync(CancellationToken cancellationToken = default) =>
        BillingHttp.RunAsync<MySubscriptions>(this, async (service, user, ct) => Ok(await service.ListMineAsync(user.Id, ct)), cancellationToken);
}

internal static class BillingHttp
{
    public static async Task<ActionResult<T>> RunAsync<T>(ControllerBase endpoint,
        Func<SubscriptionBilling, ApplicationUser, CancellationToken, Task<ActionResult<T>>> work, CancellationToken requestAborted)
    {
        var services = endpoint.HttpContext.RequestServices;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var user = await services.GetRequiredService<UserManager<ApplicationUser>>().GetUserAsync(endpoint.User);
            if (user is null || (!services.GetRequiredService<IHostEnvironment>().IsDevelopment() &&
                user.NormalizedUserName is "DEMOUSER@MICROSOFT.COM" or "ADMIN@MICROSOFT.COM"))
                return endpoint.Forbid(JwtBearerDefaults.AuthenticationScheme);
            if (!services.GetRequiredService<BillingConfiguration>().Enabled)
                return endpoint.Problem(statusCode: 503, title: "Subscription billing is not configured.");
            var billing = services.GetRequiredService<SubscriptionBilling>();
            return await work(billing, user, budget.Token);
        }
        catch (BillingProblem failure)
        {
            return endpoint.Problem(statusCode: failure.Status, title: failure.Message);
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            return endpoint.Problem(statusCode: 504, title: "Billing did not finish in time. Check My subscriptions before retrying.");
        }
        catch (Exception ex)
        {
            services.GetRequiredService<ILogger<SubscriptionPlansEndpoint>>()
                .LogError("Subscription request {TraceId} failed ({ErrorKind})", endpoint.HttpContext.TraceIdentifier, ex.GetType().Name);
            return endpoint.Problem(statusCode: 500, title: "Unable to finish the billing request. Check My subscriptions before retrying.");
        }
    }
}
