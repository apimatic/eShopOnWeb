using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Shared caller resolution and the one place SDK/service failures become HTTP answers.</summary>
public class SubscriptionEndpointSupport
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<SubscriptionEndpointSupport> _logger;

    public ISubscriptionService Service { get; }

    public SubscriptionEndpointSupport(ISubscriptionService service, UserManager<ApplicationUser> userManager,
        IHttpContextAccessor httpContextAccessor, ILogger<SubscriptionEndpointSupport> logger)
    {
        Service = service;
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    /// <summary>The caller is always derived from the token (ClaimTypes.Name), never from the request.</summary>
    public async Task<CallerIdentity?> ResolveCallerAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) return null;
        var user = await _userManager.FindByNameAsync(name);
        return user is null ? null : new CallerIdentity(user.Id, user.Email, user.UserName ?? name);
    }

    public System.Threading.CancellationToken RequestAborted =>
        _httpContextAccessor.HttpContext?.RequestAborted ?? System.Threading.CancellationToken.None;

    public Task<IResult> RunPublicAsync(Guid correlationId, string what, Func<Task<IResult>> action) =>
        RunCoreAsync(correlationId, what, action);

    public Task<IResult> RunAsync(Guid correlationId, string what, Func<CallerIdentity, Task<IResult>> action) =>
        RunCoreAsync(correlationId, what, async () =>
        {
            var caller = await ResolveCallerAsync(_httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal());
            return caller is null ? Results.Unauthorized() : await action(caller);
        });

    private async Task<IResult> RunCoreAsync(Guid correlationId, string what, Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            return Error(correlationId, what, ex.Status, ex.Message);
        }
        catch (MaxioCallException ex)
        {
            var mapped = ex.ToSubscriptionException();
            return Error(correlationId, what, mapped.Status, mapped.Message);
        }
    }

    private IResult Error(Guid correlationId, string what, HttpStatusCode status, string message)
    {
        _logger.Log((int)status >= 500 ? LogLevel.Error : LogLevel.Warning,
            "{Operation} failed correlation={CorrelationId} status={Status}: {Message}", what, correlationId, (int)status, message);
        return Results.Json(new { statusCode = (int)status, message, correlationId }, statusCode: (int)status);
    }
}
