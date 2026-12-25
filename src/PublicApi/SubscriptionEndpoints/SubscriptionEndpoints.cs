using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListSubscriptionPlansEndpoint(SubscriptionBilling billing)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<SubscriptionPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "Lists available cardless subscription plans", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        BillingResponse.RunAsync<SubscriptionPlansResponse>(async () =>
            Ok(new SubscriptionPlansResponse(await billing.ListPlansAsync(cancellationToken))));
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class CreateSubscriptionEndpoint(UserManager<ApplicationUser> users, SubscriptionBilling billing)
    : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDto>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribes the caller to a plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType(typeof(SubscriptionDto), 200)]
    [ProducesResponseType(typeof(SubscriptionDto), 201)]
    public override Task<ActionResult<SubscriptionDto>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default) => BillingResponse.RunAsync<SubscriptionDto>(async () =>
    {
        if (!ModelState.IsValid)
            return ValidationProblem();

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var user = userId == null ? null : await users.FindByIdAsync(userId);
        if (user == null)
            return Unauthorized();

        var (subscription, created) = await billing
            .SubscribeAsync(user.Id, user.Email, request.PlanHandle, cancellationToken);
        return created ? StatusCode(201, subscription) : Ok(subscription);
    });
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class ListMySubscriptionsEndpoint(UserManager<ApplicationUser> users, SubscriptionBilling billing)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [SwaggerOperation(Summary = "Lists the caller's eShop subscriptions", Tags = new[] { "Subscriptions" })]
    public override Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default) =>
        BillingResponse.RunAsync<MySubscriptionsResponse>(async () =>
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var user = userId == null ? null : await users.FindByIdAsync(userId);
            if (user == null)
                return Unauthorized();

            return Ok(new MySubscriptionsResponse(await billing
                .ListMineAsync(user.Id, cancellationToken)));
        });
}

public sealed record SubscribeRequest
{
    [Required, StringLength(255)]
    public string PlanHandle { get; init; } = "";
}

public sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlanDto> Plans);
public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);

internal static class BillingResponse
{
    internal static async Task<ActionResult<T>> RunAsync<T>(Func<Task<ActionResult<T>>> action)
    {
        try { return await action(); }
        catch (BillingException ex) { return Problem(ex.Status, ex.Message); }
        catch (MaxioException ex)
        {
            return ex.Status switch
            {
                HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable =>
                    Problem(HttpStatusCode.ServiceUnavailable, "Billing is temporarily unavailable."),
                HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout =>
                    Problem(HttpStatusCode.GatewayTimeout, "The billing provider timed out."),
                _ => Problem(HttpStatusCode.BadGateway, "The billing provider could not complete the request.")
            };
        }
    }

    private static ObjectResult Problem(HttpStatusCode status, string title) => new(new ProblemDetails
    {
        Status = (int)status,
        Title = title
    }) { StatusCode = (int)status, ContentTypes = { "application/problem+json" } };
}
