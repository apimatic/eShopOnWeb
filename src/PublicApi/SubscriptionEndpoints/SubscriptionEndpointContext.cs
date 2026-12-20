using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Groups the request-scoped dependencies needed by the subscription endpoints so each
/// endpoint has a single injected parameter, matching the existing IEndpoint convention.
/// </summary>
public sealed class SubscriptionEndpointContext
{
    private readonly IHttpContextAccessor _accessor;

    public SubscriptionEndpointContext(IHttpContextAccessor accessor, UserManager<ApplicationUser> userManager,
        ISubscriptionService service)
    {
        _accessor = accessor;
        UserManager = userManager;
        Service = service;
    }

    public HttpContext Http => _accessor.HttpContext
                               ?? throw new InvalidOperationException("No HTTP context is available.");

    public ClaimsPrincipal Principal => Http.User;

    public CancellationToken RequestAborted => Http.RequestAborted;

    public UserManager<ApplicationUser> UserManager { get; }

    public ISubscriptionService Service { get; }
}
