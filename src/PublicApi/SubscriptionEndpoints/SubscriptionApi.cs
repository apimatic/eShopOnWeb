using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Shared plumbing for the subscription endpoints: resolves the caller from the JWT identity and maps
/// billing failures to HTTP results in one place.
/// </summary>
public class SubscriptionApi
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SubscriptionApi> _logger;

    public SubscriptionApi(ISubscriptionService service, UserManager<ApplicationUser> userManager, ILogger<SubscriptionApi> logger)
    {
        Service = service;
        _userManager = userManager;
        _logger = logger;
    }

    public ISubscriptionService Service { get; }

    public async Task<IResult> RunAsync(Guid correlationId, ClaimsPrincipal principal, Func<ISubscriptionService, Subscriber?, Task<IResult>> action, bool needsSubscriber = true)
    {
        try
        {
            Subscriber? subscriber = null;
            if (needsSubscriber)
            {
                var name = principal.Identity?.Name;
                var user = string.IsNullOrEmpty(name) ? null : await _userManager.FindByNameAsync(name);
                if (user is null) return Results.Unauthorized();
                subscriber = new Subscriber(user.Id, user.UserName, user.Email);
            }
            return await action(Service, subscriber);
        }
        catch (SubscriptionException ex)
        {
            _logger.LogWarning("Subscription request {CorrelationId} failed with {Status}: {Message}", correlationId, ex.StatusCode, ex.Message);
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message, correlationId },
                statusCode: ex.StatusCode);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Subscription request {CorrelationId} was canceled or ran out of time", correlationId);
            return Results.Json(new { statusCode = 504, message = "The request was canceled or timed out.", correlationId }, statusCode: 504);
        }
    }
}
