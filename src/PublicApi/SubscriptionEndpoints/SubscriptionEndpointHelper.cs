using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Scoped helper shared by the subscription endpoints: identity from the JWT, and one place where
/// service failures become HTTP results (same failure kind -> same status, everywhere).
/// </summary>
public class SubscriptionEndpointHelper
{
    private readonly ISubscriptionService _service;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionEndpointHelper> _logger;

    public SubscriptionEndpointHelper(ISubscriptionService service, UserManager<ApplicationUser> users,
        ILogger<SubscriptionEndpointHelper> logger)
    {
        _service = service;
        _users = users;
        _logger = logger;
    }

    public async Task<IResult> Run(HttpContext http, Guid correlationId, string operation,
        Func<ISubscriptionService, SubscriptionCaller?, Task<object>> action, bool needsCaller = true)
    {
        using var scope = _logger.BeginScope(new Dictionary<string, object>
            { ["CorrelationId"] = correlationId, ["Operation"] = operation });
        var started = DateTime.UtcNow;
        try
        {
            SubscriptionCaller? caller = null;
            if (needsCaller)
            {
                caller = await ResolveCaller(http.User);
                if (caller is null) return Results.Unauthorized();
            }

            var result = await action(_service, caller);
            _logger.LogInformation("{Operation} succeeded in {Elapsed} ms", operation,
                (int)(DateTime.UtcNow - started).TotalMilliseconds);
            return Results.Json(result);
        }
        catch (SubscriptionException ex)
        {
            _logger.LogWarning("{Operation} failed: {Failure}", operation, ex.Failure);
            var status = ex.Failure switch
            {
                SubscriptionFailure.NotFound => StatusCodes.Status404NotFound,
                SubscriptionFailure.Invalid => StatusCodes.Status400BadRequest,
                SubscriptionFailure.Conflict => StatusCodes.Status409Conflict,
                SubscriptionFailure.Rejected => StatusCodes.Status422UnprocessableEntity,
                SubscriptionFailure.Throttled => StatusCodes.Status429TooManyRequests,
                SubscriptionFailure.Timeout => StatusCodes.Status504GatewayTimeout,
                SubscriptionFailure.Unavailable => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status502BadGateway,
            };
            return Error(status, ex.Message, correlationId);
        }
    }

    public static IResult Error(int status, string message, Guid correlationId) =>
        Results.Json(new { statusCode = status, message, correlationId }, statusCode: status);

    private async Task<SubscriptionCaller?> ResolveCaller(ClaimsPrincipal principal)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name) ?? principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) return null;

        var key = name.Trim().ToLowerInvariant();
        var user = await _users.FindByNameAsync(name);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email!
            : key.Contains('@') ? key
            : $"{key}@eshoponweb.invalid";
        var local = email.Split('@')[0];
        return new SubscriptionCaller(key, email, string.IsNullOrWhiteSpace(local) ? "eShop" : local, "Shopper");
    }
}
