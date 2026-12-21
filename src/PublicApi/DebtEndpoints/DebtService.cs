using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Debt manager logic shared by the /api/debts endpoints.
/// </summary>
public class DebtService
{
    public const string SPINWHEEL_USER_CLAIM = "spinwheel:userId";

    private readonly SpinwheelClient _client;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly RefreshCoordinator _refreshes;

    public DebtService(SpinwheelClient client, UserManager<ApplicationUser> userManager, RefreshCoordinator refreshes)
    {
        _client = client;
        _userManager = userManager;
        _refreshes = refreshes;
    }

    private async Task<ApplicationUser> FindShopperAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name;
        var shopper = string.IsNullOrEmpty(name) ? null : await _userManager.FindByNameAsync(name);
        return shopper ?? throw new DebtApiException(401, "The signed-in shopper could not be identified.");
    }

    private async Task<string> LinkedUserIdAsync(ClaimsPrincipal principal)
    {
        var shopper = await FindShopperAsync(principal);
        var claim = (await _userManager.GetClaimsAsync(shopper)).FirstOrDefault(c => c.Type == SPINWHEEL_USER_CLAIM);
        return claim?.Value
            ?? throw new DebtApiException(409, "No Spinwheel user is linked to this shopper yet; link one with PUT /api/debts/link first.");
    }

    private static async Task<T> Spinwheel<T>(Func<Task<T>> call, string context)
    {
        try { return await call(); }
        catch (SpinwheelException ex) { throw ex.ToApiException(context); }
    }

    public async Task LinkAsync(ClaimsPrincipal principal, string? userId, CancellationToken ct)
    {
        if (!Guid.TryParse(userId, out var parsed))
            throw new DebtApiException(400, "userId must be a Spinwheel user ID (a UUID).");
        var id = parsed.ToString();

        var shopper = await FindShopperAsync(principal);
        var existing = (await _userManager.GetClaimsAsync(shopper)).Where(c => c.Type == SPINWHEEL_USER_CLAIM).ToList();
        if (existing.Count == 1 && string.Equals(existing[0].Value, id, StringComparison.OrdinalIgnoreCase))
            return; // already linked: linking again is a success

        var owners = await _userManager.GetUsersForClaimAsync(new Claim(SPINWHEEL_USER_CLAIM, id));
        if (owners.Any(o => o.Id != shopper.Id))
            throw new DebtApiException(409, "That Spinwheel user is already linked to another shopper.");

        try
        {
            await _client.GetDebtsAsync(id, ct);
        }
        catch (SpinwheelException ex) when (ex.StatusCode == 404)
        {
            throw new DebtApiException(404, "Spinwheel does not know that user.");
        }
        catch (SpinwheelException ex)
        {
            throw ex.ToApiException("The Spinwheel user could not be checked");
        }

        var removed = existing.Count == 0 || (await _userManager.RemoveClaimsAsync(shopper, existing)).Succeeded;
        var added = removed && (await _userManager.AddClaimAsync(shopper, new Claim(SPINWHEEL_USER_CLAIM, id))).Succeeded;
        if (!added) throw new DebtApiException(500, "The link could not be saved.");
    }

    public async Task<IReadOnlyList<Debt>> ListAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        var userId = await LinkedUserIdAsync(principal);
        return await Spinwheel(() => _client.GetDebtsAsync(userId, ct), "Debts could not be read");
    }

    public async Task SaveDetailsAsync(ClaimsPrincipal principal, string debtId, DebtDetails? details, CancellationToken ct)
    {
        var userId = await LinkedUserIdAsync(principal);
        var debts = await Spinwheel(() => _client.GetDebtsAsync(userId, ct), "Debts could not be read");
        var debt = debts.FirstOrDefault(d => d.DebtId == debtId)
            ?? throw new DebtApiException(404, "Spinwheel does not know this debt.");

        var invalid = DebtDetailsValidator.Validate(details, debt.Kind);
        if (invalid != null) throw new DebtApiException(400, invalid);

        await Spinwheel(async () => { await _client.UpdateDebtAsync(userId, debt, details!, ct); return 0; }, "The details were not saved");
    }

    public record PayableResult(string DebtId, bool Saved, string? Reason, bool CanBePaid);

    public async Task<IReadOnlyList<PayableResult>> MakePayableAsync(
        ClaimsPrincipal principal, IReadOnlyList<(string? DebtId, DebtDetails? Details)> sent, CancellationToken ct)
    {
        var userId = await LinkedUserIdAsync(principal);
        var known = (await Spinwheel(() => _client.GetDebtsAsync(userId, ct), "Debts could not be read"))
            .GroupBy(d => d.DebtId).ToDictionary(g => g.Key, g => g.First());

        var outcomes = new List<(string DebtId, bool Saved, string? Reason)>();
        foreach (var (debtId, details) in sent)
        {
            var id = debtId ?? "";
            if (!known.TryGetValue(id, out var debt))
            {
                outcomes.Add((id, false, "Spinwheel does not know this debt."));
                continue;
            }
            var invalid = DebtDetailsValidator.Validate(details, debt.Kind);
            if (invalid != null)
            {
                outcomes.Add((id, false, invalid));
                continue;
            }
            try
            {
                await _client.UpdateDebtAsync(userId, debt, details!, ct);
                outcomes.Add((id, true, null));
            }
            catch (SpinwheelException ex)
            {
                outcomes.Add((id, false, ex.ToApiException("The details were not saved").Message));
            }
            catch (DebtApiException ex) when (ex.StatusCode != 503)
            {
                outcomes.Add((id, false, ex.Message));
            }
        }

        var fresh = (await Spinwheel(() => _client.GetDebtsAsync(userId, ct), "Debts could not be read"))
            .GroupBy(d => d.DebtId).ToDictionary(g => g.Key, g => g.First());
        return outcomes
            .Select(o => new PayableResult(o.DebtId, o.Saved, o.Reason, fresh.TryGetValue(o.DebtId, out var d) && d.CanBePaid))
            .ToList();
    }

    public async Task<IReadOnlyList<Debt>> RefreshAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        var userId = await LinkedUserIdAsync(principal);
        await _refreshes.RefreshAsync(_client, userId, ct);
        return await Spinwheel(() => _client.GetDebtsAsync(userId, ct), "Debts could not be read");
    }
}
