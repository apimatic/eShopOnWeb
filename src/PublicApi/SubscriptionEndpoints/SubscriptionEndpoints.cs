using System;
using System.Collections.Generic;
using System.Net;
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
using Microsoft.Extensions.Logging;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest { public string? ProductHandle { get; set; } }
internal sealed class InvalidSubscriptionRequestException : Exception { public InvalidSubscriptionRequestException(string message) : base(message) { } }
internal sealed class UnknownShopperException : Exception { }

internal static class SubscriptionEndpointSupport
{
    public static async Task<ApplicationUser> CurrentUser(UserManager<ApplicationUser> users, ClaimsPrincipal principal) =>
        await users.FindByIdAsync(principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? "") ?? throw new UnknownShopperException();

    public static async Task<ActionResult<T>> Execute<T>(Func<Task<T>> action, HttpContext context, ILogger logger)
    {
        try { return new OkObjectResult(await action()); }
        catch (InvalidSubscriptionRequestException e) { return new BadRequestObjectResult(new { error = e.Message }); }
        catch (UnknownShopperException) { return new UnauthorizedResult(); }
        catch (UnknownPlanException) { return new BadRequestObjectResult(new { error = "The selected plan is not available." }); }
        catch (EnrollmentPendingException) { return new ConflictObjectResult(new { error = "Enrollment is pending reconciliation. Retry later or contact support." }); }
        catch (MaxioException e)
        {
            logger.LogWarning("Billing request failed with status {Status}", (int?)e.Status);
            return new ObjectResult(new { error = "Billing could not complete the request. If enrollment was submitted, retry later or contact support." }) { StatusCode = e.Status == HttpStatusCode.UnprocessableEntity ? 422 : 502 };
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            logger.LogError("Subscription request failed: {ExceptionType}", e.GetType().Name);
            return new ObjectResult(new { error = "The subscription request could not be completed." }) { StatusCode = 500 };
        }
    }
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscriptionPlansEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<IReadOnlyList<Plan>>
{
    private readonly SubscriptionService _service;
    private readonly ILogger<SubscriptionPlansEndpoint> _logger;
    public SubscriptionPlansEndpoint(SubscriptionService service, ILogger<SubscriptionPlansEndpoint> logger) { _service = service; _logger = logger; }

    [HttpGet("api/subscription-plans")]
    [SwaggerOperation(Summary = "List subscription plans", OperationId = "subscriptions.plans", Tags = new[] { "SubscriptionEndpoints" })]
    public override Task<ActionResult<IReadOnlyList<Plan>>> HandleAsync(CancellationToken cancellationToken = default) =>
        SubscriptionEndpointSupport.Execute(() => _service.Plans(cancellationToken), HttpContext, _logger);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class SubscribeEndpoint : EndpointBaseAsync.WithRequest<SubscribeRequest>.WithActionResult<Subscription>
{
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscribeEndpoint> _logger;
    public SubscribeEndpoint(SubscriptionService service, UserManager<ApplicationUser> users, ILogger<SubscribeEndpoint> logger) { _service = service; _users = users; _logger = logger; }

    [HttpPost("api/subscriptions")]
    [SwaggerOperation(Summary = "Subscribe to a plan", OperationId = "subscriptions.create", Tags = new[] { "SubscriptionEndpoints" })]
    public override Task<ActionResult<Subscription>> HandleAsync([FromBody] SubscribeRequest request, CancellationToken cancellationToken = default) =>
        SubscriptionEndpointSupport.Execute(async () =>
        {
            if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 255)
                throw new InvalidSubscriptionRequestException("A valid productHandle is required.");
            var user = await SubscriptionEndpointSupport.CurrentUser(_users, User);
            if (string.IsNullOrWhiteSpace(user.Email)) throw new InvalidSubscriptionRequestException("An email address is required for billing.");
            return await _service.Subscribe(user, request.ProductHandle, cancellationToken);
        }, HttpContext, _logger);
}

[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public class MySubscriptionsEndpoint : EndpointBaseAsync.WithoutRequest.WithActionResult<Subscription[]>
{
    private readonly SubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MySubscriptionsEndpoint> _logger;
    public MySubscriptionsEndpoint(SubscriptionService service, UserManager<ApplicationUser> users, ILogger<MySubscriptionsEndpoint> logger) { _service = service; _users = users; _logger = logger; }

    [HttpGet("api/my-subscriptions")]
    [SwaggerOperation(Summary = "List my subscriptions", OperationId = "subscriptions.mine", Tags = new[] { "SubscriptionEndpoints" })]
    public override Task<ActionResult<Subscription[]>> HandleAsync(CancellationToken cancellationToken = default) =>
        SubscriptionEndpointSupport.Execute(async () => await _service.Mine(await SubscriptionEndpointSupport.CurrentUser(_users, User), cancellationToken), HttpContext, _logger);
}
