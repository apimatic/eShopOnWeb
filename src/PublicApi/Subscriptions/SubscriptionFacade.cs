using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Resolves the caller from the JWT (never from the request body) and delegates to Maxio.</summary>
public class SubscriptionFacade
{
    private readonly MaxioSubscriptionService _maxio;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IHttpContextAccessor _http;

    public SubscriptionFacade(MaxioSubscriptionService maxio, UserManager<ApplicationUser> users, IHttpContextAccessor http)
    {
        _maxio = maxio;
        _users = users;
        _http = http;
    }

    public Task<PlanList> ListPlansAsync() => _maxio.ListPlansAsync(Aborted);

    public async Task<SubscriptionInfo> SubscribeAsync(string? planHandle)
    {
        var user = await CurrentUser();
        var handle = string.IsNullOrWhiteSpace(planHandle) ? _maxio.DefaultPlanHandle : planHandle.Trim();
        if (handle is null) throw new BillingException(400, "planHandle is required.");
        return await _maxio.SubscribeAsync(user.Id, user.Email ?? user.UserName!, handle);
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> MineAsync()
    {
        var user = await CurrentUser();
        return await _maxio.ListForUserAsync(user.Id, Aborted);
    }

    private CancellationToken Aborted => _http.HttpContext?.RequestAborted ?? CancellationToken.None;

    private async Task<ApplicationUser> CurrentUser()
    {
        var name = _http.HttpContext?.User.FindFirstValue(ClaimTypes.Name);
        var user = name is null ? null : await _users.FindByNameAsync(name);
        return user ?? throw new BillingException(401, "Unknown user.");
    }
}
