using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Resolves the caller from the JWT (it carries only the username) and turns subscription failures into HTTP results,
/// identically for every endpoint.
/// </summary>
public class SubscriptionFacade
{
    private readonly UserManager<ApplicationUser> _users;
    private readonly ISubscriptionService _service;

    public SubscriptionFacade(UserManager<ApplicationUser> users, ISubscriptionService service)
    {
        _users = users;
        _service = service;
    }

    public Task<IResult> PlansAsync(Func<PlanList, IResult> ok, CancellationToken ct) =>
        Run(() => _service.ListPlansAsync(ct), ok);

    public Task<IResult> SubscribeAsync(ClaimsPrincipal principal, string? plan, Func<SubscriptionDto, IResult> ok) =>
        Run(async () => await _service.SubscribeAsync(await WhoAsync(principal), plan ?? string.Empty), ok);

    public Task<IResult> MineAsync(ClaimsPrincipal principal, Func<IReadOnlyList<SubscriptionDto>, IResult> ok, CancellationToken ct) =>
        Run(async () => await _service.ListMineAsync(await WhoAsync(principal), ct), ok);

    public Task<IResult> SwitchAsync(ClaimsPrincipal principal, int id, string? plan, Func<SubscriptionDto, IResult> ok) =>
        Run(async () => await _service.SwitchAsync(await WhoAsync(principal), id, plan ?? string.Empty), ok);

    public Task<IResult> CancelAsync(ClaimsPrincipal principal, int id, Func<SubscriptionDto, IResult> ok) =>
        Run(async () => await _service.CancelAsync(await WhoAsync(principal), id), ok);

    private async Task<Subscriber> WhoAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        var user = string.IsNullOrEmpty(name) ? null : await _users.FindByNameAsync(name);
        if (user is null)
            throw new SubscriptionException(SubscriptionFailure.Unauthorized, "Unknown user.");
        return new Subscriber(user.Id, user.UserName ?? name!, user.Email);
    }

    private static async Task<IResult> Run<T>(Func<Task<T>> call, Func<T, IResult> ok)
    {
        try
        {
            return ok(await call());
        }
        catch (SubscriptionException ex)
        {
            var (status, title) = ex.Failure switch
            {
                SubscriptionFailure.BadRequest => (StatusCodes.Status400BadRequest, "Bad request"),
                SubscriptionFailure.Unauthorized => (StatusCodes.Status401Unauthorized, "Unauthorized"),
                SubscriptionFailure.NotFound => (StatusCodes.Status404NotFound, "Not found"),
                SubscriptionFailure.Refused => (StatusCodes.Status422UnprocessableEntity, "Billing refused the request"),
                SubscriptionFailure.Timeout => (StatusCodes.Status504GatewayTimeout, "Billing timed out"),
                _ => (StatusCodes.Status502BadGateway, "Billing unavailable")
            };
            return Results.Problem(detail: ex.Message, statusCode: status, title: title);
        }
    }
}
