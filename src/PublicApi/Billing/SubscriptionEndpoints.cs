using System;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.Billing;

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[BillingErrors]
public sealed class ListSubscriptionPlansEndpoint(SubscriptionService billing)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<SubscriptionPlansResponse>
{
    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "Lists plans available for self-service enrollment", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<SubscriptionPlansResponse>> HandleAsync(CancellationToken cancellationToken = default)
        => await billing.ListPlansAsync(cancellationToken);
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[BillingErrors]
public sealed class SubscribeEndpoint(UserManager<ApplicationUser> users, SubscriptionService billing)
    : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<SubscriptionDetails>
{
    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Enrolls the authenticated shopper in a plan", Tags = new[] { "Subscriptions" })]
    [ProducesResponseType<SubscriptionDetails>(StatusCodes.Status201Created)]
    [ProducesResponseType<SubscriptionDetails>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public override async Task<ActionResult<SubscriptionDetails>> HandleAsync([FromBody] SubscribeRequest request,
        CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
            return Unauthorized();

        var handle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(handle) || handle.Length > 255 || handle.Contains('/') || handle.Contains('\\') ||
            (request.FirstName?.Length ?? 0) > 100 || (request.LastName?.Length ?? 0) > 100)
            return Problem(statusCode: 400, title: "Provide a valid plan handle and optional billing contact names.");

        var (subscription, created) = await billing.SubscribeAsync(user, request, handle, cancellationToken);
        return created ? StatusCode(StatusCodes.Status201Created, subscription) : Ok(subscription);
    }
}

[ApiController]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[BillingErrors]
public sealed class ListMySubscriptionsEndpoint(UserManager<ApplicationUser> users, SubscriptionService billing)
    : EndpointBaseAsync.WithoutRequest.WithActionResult<MySubscriptionsResponse>
{
    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "Lists the authenticated shopper's Maxio subscriptions", Tags = new[] { "Subscriptions" })]
    public override async Task<ActionResult<MySubscriptionsResponse>> HandleAsync(CancellationToken cancellationToken = default)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
            return Unauthorized();
        return await billing.ListMineAsync(user, cancellationToken);
    }
}

internal sealed class BillingErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        switch (context.Exception)
        {
            case EnrollmentException enrollment:
                Respond(context, enrollment.StatusCode, enrollment.Message);
                break;
            case MaxioException provider:
                context.HttpContext.RequestServices.GetRequiredService<ILogger<BillingErrorsAttribute>>()
                    .LogWarning("Billing provider request failed (upstream status {Status}).", provider.StatusCode);
                Respond(context, provider.Unavailable ? 503 : 502, "Billing is temporarily unavailable.");
                break;
            case OperationCanceledException when context.HttpContext.RequestAborted.IsCancellationRequested:
                break;
            default:
                context.HttpContext.RequestServices.GetRequiredService<ILogger<BillingErrorsAttribute>>()
                    .LogError(context.Exception, "Unexpected subscription billing failure.");
                Respond(context, 500, "Billing could not complete this request.");
                break;
        }
    }

    private static void Respond(ExceptionContext context, int status, string title)
    {
        context.Result = new ObjectResult(new ProblemDetails { Status = status, Title = title })
        {
            StatusCode = status,
            ContentTypes = { "application/problem+json" }
        };
        context.ExceptionHandled = true;
    }
}
