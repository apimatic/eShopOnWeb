using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Shared by the subscription endpoints: resolves the caller from the JWT (never from the request body)
/// and turns billing failures into distinct, caller-safe HTTP results.
/// </summary>
public class SubscriptionApiHandler
{
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionApiHandler> _logger;

    public SubscriptionApiHandler(UserManager<ApplicationUser> users, ILogger<SubscriptionApiHandler> logger)
    {
        _users = users;
        _logger = logger;
    }

    public async Task<IResult> RunAsync(ClaimsPrincipal principal, Guid correlationId, Func<SubscriptionCaller, Task<IResult>> action)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await _users.FindByNameAsync(name);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
            return Results.Unauthorized();

        try
        {
            return await action(new SubscriptionCaller(user.Id, user.Email, user.UserName ?? name!));
        }
        catch (SubscriptionException ex)
        {
            _logger.LogWarning("Subscription request {CorrelationId} failed: {Failure}", correlationId, ex.Failure);
            var status = ex.Failure switch
            {
                SubscriptionFailure.InvalidPlan => StatusCodes.Status400BadRequest,
                SubscriptionFailure.NotFound => StatusCodes.Status404NotFound,
                SubscriptionFailure.Conflict => StatusCodes.Status409Conflict,
                SubscriptionFailure.Rejected => StatusCodes.Status422UnprocessableEntity,
                SubscriptionFailure.Timeout => StatusCodes.Status504GatewayTimeout,
                _ => StatusCodes.Status502BadGateway
            };
            return Results.Problem(detail: ex.Message, statusCode: status, extensions: new System.Collections.Generic.Dictionary<string, object?> { ["correlationId"] = correlationId });
        }
    }
}
