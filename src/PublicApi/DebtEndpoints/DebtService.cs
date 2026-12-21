using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class PayableResult
{
    public string DebtId { get; set; } = "";
    public bool Saved { get; set; }
    public string? Reason { get; set; }
    public bool CanBePaid { get; set; }
}

/// <summary>The debt manager: all four features plus linking a shopper to a Spinwheel user.</summary>
public class DebtService
{
    public const string LINK_CLAIM_TYPE = "spinwheel:userId";

    private readonly SpinwheelClient _spinwheel;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly RefreshCoordinator _refreshes;

    public DebtService(SpinwheelClient spinwheel, UserManager<ApplicationUser> userManager, RefreshCoordinator refreshes)
    {
        _spinwheel = spinwheel;
        _userManager = userManager;
        _refreshes = refreshes;
    }

    // ---- linking ----------------------------------------------------------------

    public async Task LinkAsync(ClaimsPrincipal principal, string? spinwheelUserId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(spinwheelUserId) || !Guid.TryParse(spinwheelUserId, out var parsed))
            throw new DebtException(400, "userId must be a Spinwheel user ID (a UUID).");
        var id = parsed.ToString();

        var shopper = await FindShopperAsync(principal);
        var claims = await _userManager.GetClaimsAsync(shopper);
        var existing = claims.FirstOrDefault(c => c.Type == LINK_CLAIM_TYPE);
        if (existing != null)
        {
            // The app retries, so linking the same user again is a success.
            if (string.Equals(existing.Value, id, StringComparison.OrdinalIgnoreCase)) return;
            throw new DebtException(409, "A Spinwheel user is already linked to this shopper.");
        }

        var others = await _userManager.GetUsersForClaimAsync(new Claim(LINK_CLAIM_TYPE, id));
        if (others.Any(u => u.Id != shopper.Id))
            throw new DebtException(409, "That Spinwheel user is already linked to another shopper.");

        try
        {
            await _spinwheel.GetUserAsync(id, ct);
        }
        catch (SpinwheelException ex)
        {
            throw ex.UpstreamStatus is 400 or 404
                ? new DebtException(404, $"Spinwheel does not know this user: {ex.Message}")
                : ex.ToDebtException();
        }

        var result = await _userManager.AddClaimAsync(shopper, new Claim(LINK_CLAIM_TYPE, id));
        if (!result.Succeeded)
        {
            // A concurrent retry may have linked it in the meantime.
            var again = (await _userManager.GetClaimsAsync(shopper)).FirstOrDefault(c => c.Type == LINK_CLAIM_TYPE);
            if (again != null && string.Equals(again.Value, id, StringComparison.OrdinalIgnoreCase)) return;
            throw new DebtException(409, "The Spinwheel user could not be linked.");
        }
    }

    // ---- feature 1 --------------------------------------------------------------

    public async Task<List<DebtDto>> ListDebtsAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        var userId = await LinkedUserIdAsync(principal);
        return (await FetchDebtsAsync(userId, ct)).Select(d => d.ToDto()).ToList();
    }

    // ---- feature 2 --------------------------------------------------------------

    public async Task SaveDetailsAsync(ClaimsPrincipal principal, string debtId, DebtDetails? details, CancellationToken ct)
    {
        var userId = await LinkedUserIdAsync(principal);
        var debts = await FetchDebtsAsync(userId, ct);
        var debt = debts.FirstOrDefault(d => d.Id == debtId)
            ?? throw new DebtException(404, $"Spinwheel does not know a debt with id {debtId}.");

        var invalid = DebtDetailsMapper.Validate(debt.Kind, details);
        if (invalid != null) throw new DebtException(400, invalid);

        await SaveAsync(userId, debt, details!, ct);
    }

    private async Task SaveAsync(string userId, SpinwheelDebt debt, DebtDetails details, CancellationToken ct)
    {
        var (path, secure, body) = DebtDetailsMapper.ToUpdate(userId, debt, details);
        try
        {
            await _spinwheel.PatchAsync(path, secure, body, ct);
        }
        catch (SpinwheelException ex)
        {
            throw ex.UpstreamStatus == 404
                ? new DebtException(404, $"Spinwheel does not know a debt with id {debt.Id}.")
                : ex.ToDebtException();
        }
    }

    // ---- feature 3 --------------------------------------------------------------

    public async Task<List<PayableResult>> MakePayableAsync(ClaimsPrincipal principal, List<(string? DebtId, DebtDetails? Details)> sent, CancellationToken ct)
    {
        if (sent == null || sent.Count == 0)
            throw new DebtException(400, "Send at least one debt with its details.");

        var userId = await LinkedUserIdAsync(principal);
        var debts = (await FetchDebtsAsync(userId, ct)).ToDictionary(d => d.Id);

        var results = new List<PayableResult>();
        var seen = new HashSet<string>();
        foreach (var (debtId, details) in sent)
        {
            var result = new PayableResult { DebtId = debtId ?? "" };
            results.Add(result);

            if (string.IsNullOrWhiteSpace(debtId))
            {
                result.Reason = "debtId is required.";
                continue;
            }
            if (!seen.Add(debtId))
            {
                result.Reason = "This debt was sent more than once; only its first entry is used.";
                continue;
            }
            if (!debts.TryGetValue(debtId, out var debt))
            {
                result.Reason = $"Spinwheel does not know a debt with id {debtId}.";
                continue;
            }
            var invalid = DebtDetailsMapper.Validate(debt.Kind, details);
            if (invalid != null)
            {
                result.Reason = invalid;
                continue;
            }

            try
            {
                await SaveAsync(userId, debt, details!, ct);
                result.Saved = true;
            }
            catch (DebtException ex)
            {
                result.Reason = ex.Message;
            }
        }

        var after = (await FetchDebtsAsync(userId, ct)).ToDictionary(d => d.Id);
        foreach (var r in results)
        {
            r.CanBePaid = after.TryGetValue(r.DebtId, out var d) && d.CanBePaid;
        }
        return results;
    }

    // ---- feature 4 --------------------------------------------------------------

    public async Task<List<DebtDto>> RefreshAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        var userId = await LinkedUserIdAsync(principal);
        await _refreshes.RunAsync(userId, _spinwheel, ct);
        return (await FetchDebtsAsync(userId, ct)).Select(d => d.ToDto()).ToList();
    }

    // ---- helpers ----------------------------------------------------------------

    private async Task<List<SpinwheelDebt>> FetchDebtsAsync(string userId, CancellationToken ct)
    {
        try
        {
            return SpinwheelDebt.ParseUser(await _spinwheel.GetUserAsync(userId, ct));
        }
        catch (SpinwheelException ex)
        {
            throw ex.ToDebtException();
        }
    }

    private async Task<ApplicationUser> FindShopperAsync(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name
            ?? principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst("unique_name")?.Value
            ?? principal.FindFirst("name")?.Value;
        if (string.IsNullOrEmpty(name))
            throw new DebtException(400, "The token does not identify a shopper.");
        return await _userManager.FindByNameAsync(name)
            ?? throw new DebtException(404, "The signed-in shopper no longer exists.");
    }

    private async Task<string> LinkedUserIdAsync(ClaimsPrincipal principal)
    {
        var shopper = await FindShopperAsync(principal);
        var claim = (await _userManager.GetClaimsAsync(shopper)).FirstOrDefault(c => c.Type == LINK_CLAIM_TYPE);
        return claim?.Value
            ?? throw new DebtException(409, "No Spinwheel user is linked to this shopper yet. Link one with PUT /api/debts/link.");
    }
}

/// <summary>
/// Keeps one balance refresh per shopper. A request made while a refresh is running (or just finished)
/// picks that refresh up instead of starting another. Holds only small, pruned state so it can live
/// for weeks.
/// </summary>
public class RefreshCoordinator
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RecentWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan GiveUpOnStuckAfter = TimeSpan.FromMinutes(15);

    private class State
    {
        public string ExtRequestId = "";
        public DateTimeOffset StartedAt;
        public DateTimeOffset? CompletedAt;
    }

    // fixed number of locks, so memory does not grow with the number of shoppers
    private readonly SemaphoreSlim[] _stripes = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly ConcurrentDictionary<string, State> _states = new();
    private readonly TimeProvider _time;

    public RefreshCoordinator() : this(TimeProvider.System) { }
    public RefreshCoordinator(TimeProvider time) { _time = time; }

    public async Task RunAsync(string userId, SpinwheelClient spinwheel, CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + WaitLimit;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(WaitLimit);

        State state;
        try
        {
            state = await GetOrStartAsync(userId, spinwheel, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw StillRunning();
        }
        catch (SpinwheelException ex)
        {
            throw ex.ToDebtException();
        }

        if (state.CompletedAt != null) return;

        while (true)
        {
            bool done;
            try
            {
                done = await IsDoneAsync(userId, state, spinwheel, limit.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw StillRunning();
            }
            catch (SpinwheelException ex) when (ex.IsTransient)
            {
                done = false; // try again until the deadline
            }
            catch (SpinwheelException ex)
            {
                Forget(userId, state);
                throw ex.ToDebtException();
            }

            if (done) return;
            if (_time.GetUtcNow() + PollEvery >= deadline) throw StillRunning();
            try
            {
                await Task.Delay(PollEvery, _time, limit.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw StillRunning();
            }
        }
    }

    private static DebtException StillRunning() =>
        new(409, "The refresh is still running. Try again shortly to pick it up.");

    private async Task<State> GetOrStartAsync(string userId, SpinwheelClient spinwheel, CancellationToken ct)
    {
        var gate = _stripes[(uint)userId.GetHashCode() % (uint)_stripes.Length];
        await gate.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            Prune(now);

            if (_states.TryGetValue(userId, out var current))
            {
                var recentlyDone = current.CompletedAt != null && now - current.CompletedAt < RecentWindow;
                var running = current.CompletedAt == null && now - current.StartedAt < GiveUpOnStuckAfter;
                if (recentlyDone || running) return current;
                _states.TryRemove(userId, out _);
            }

            var user = await spinwheel.GetUserAsync(userId, ct);
            var eligible = SpinwheelDebt.ParseUser(user).Where(d => d.SupportsBalanceRefresh).ToList();
            if (eligible.Count == 0)
                throw new DebtException(409, "None of the shopper's debts supports a balance refresh, so there is nothing to refresh.");

            var extRequestId = Guid.NewGuid().ToString();
            var body = new JsonObject
            {
                ["extRequestId"] = extRequestId,
                ["creditCards"] = new JsonArray(eligible.Select(d => (JsonNode)new JsonObject
                {
                    ["id"] = d.Id,
                    ["capabilities"] = new JsonArray("REALTIME_BALANCE")
                }).ToArray())
            };
            await spinwheel.RequestRefreshAsync(userId, body, ct);

            var started = new State { ExtRequestId = extRequestId, StartedAt = now };
            _states[userId] = started;
            return started;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> IsDoneAsync(string userId, State state, SpinwheelClient spinwheel, CancellationToken ct)
    {
        if (state.CompletedAt != null) return true;

        var status = await spinwheel.GetRefreshStatusAsync(userId, state.ExtRequestId, ct);
        var items = (status["data"] as JsonArray)?.Select(i => i?["refreshTransactionStatus"]?.GetValue<string>()).ToList()
                    ?? new List<string?>();
        if (items.Count == 0 || items.Any(s => s == "IN_PROGRESS")) return false;

        if (items.All(s => s == "FAILED"))
        {
            Forget(userId, state);
            throw new DebtException(409, "Spinwheel could not refresh the balances. Try again later.");
        }

        state.CompletedAt ??= _time.GetUtcNow();
        return true;
    }

    private void Forget(string userId, State state) =>
        _states.TryRemove(new KeyValuePair<string, State>(userId, state));

    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, s) in _states)
        {
            var expired = s.CompletedAt != null
                ? now - s.CompletedAt > RecentWindow
                : now - s.StartedAt > GiveUpOnStuckAfter;
            if (expired) _states.TryRemove(new KeyValuePair<string, State>(key, s));
        }
    }
}
