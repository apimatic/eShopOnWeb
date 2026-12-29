using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Shared by the subscription endpoints: resolves the caller from the JWT (never from a body or route),
/// runs the operation, and maps billing failures to HTTP results the same way everywhere.
/// </summary>
public class SubscriptionCaller
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionCaller> _logger;

    public ISubscriptionService Subscriptions { get; }

    public SubscriptionCaller(UserManager<ApplicationUser> userManager, ISubscriptionService subscriptions,
        ILogger<SubscriptionCaller> logger)
    {
        _userManager = userManager;
        Subscriptions = subscriptions;
        _logger = logger;
    }

    public async Task<IResult> RunAsync(string endpoint, Guid correlationId, ClaimsPrincipal principal,
        Func<SubscriptionUser, Task<IResult>> action)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await _userManager.FindByNameAsync(name);
        if (user is null) return Results.Unauthorized();

        var caller = new SubscriptionUser(user.Id, user.Email ?? user.UserName ?? user.Id);
        try
        {
            var result = await action(caller);
            _logger.LogInformation("{Endpoint} ok for user {UserId} (correlation {CorrelationId})", endpoint, user.Id, correlationId);
            return result;
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("{Endpoint} failed for user {UserId}: {Kind} (correlation {CorrelationId})", endpoint, user.Id, ex.Kind, correlationId);
            return ToResult(ex, correlationId);
        }
    }

    private static IResult ToResult(BillingException ex, Guid correlationId)
    {
        var (status, message) = ex.Kind switch
        {
            BillingFailureKind.InvalidRequest => (StatusCodes.Status400BadRequest, ex.Message),
            BillingFailureKind.NotFound => (StatusCodes.Status404NotFound, ex.Message),
            BillingFailureKind.Rejected => (StatusCodes.Status422UnprocessableEntity, ex.Message),
            _ => (StatusCodes.Status503ServiceUnavailable, ex.Message),
        };
        return Results.Json(new { statusCode = status, message, correlationId }, statusCode: status);
    }
}

/// <summary>What a subscription endpoint handler needs besides its request: the caller's principal, the shared helper and the abort token.</summary>
public sealed record SubscriptionCall(ClaimsPrincipal User, SubscriptionCaller Caller, System.Threading.CancellationToken Ct);
