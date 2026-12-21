using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.Extensions.Logging;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Debts;

/// <summary>The debts list answered by features 1 and 4.</summary>
public sealed record DebtList(IReadOnlyList<DebtDto> Debts, bool Partial, string? PartialReason);

/// <summary>One line of feature 3's answer.</summary>
public sealed record PayableResult(string DebtId, bool Saved, string? Reason, bool CanBePaid);

/// <summary>One debt's details as sent to feature 3.</summary>
public sealed record PayableEntry(string DebtId, DebtDetailsInput Details);

/// <summary>
/// The debt manager. Every operation works on the Spinwheel user linked to the caller's JWT name, never on an id
/// taken from the request.
/// </summary>
public sealed class DebtManager
{
    /// <summary>How long feature 4 waits for Spinwheel's fresh balance data.</summary>
    public static readonly TimeSpan RefreshWait = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan RefreshPollInterval = TimeSpan.FromSeconds(2);

    private const string UnknownDebt = "Spinwheel does not know this debt.";
    private const int MaxRefreshProbe = 50;

    private readonly SpinwheelGateway _spinwheel;
    private readonly ISpinwheelLinkStore _links;
    private readonly Converge _converge;
    private readonly TimeProvider _time;
    private readonly ILogger<DebtManager> _logger;

    public DebtManager(SpinwheelGateway spinwheel, ISpinwheelLinkStore links, Converge converge,
        ILogger<DebtManager> logger, TimeProvider? time = null)
    {
        _spinwheel = spinwheel;
        _links = links;
        _converge = converge;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    // ================================================================ link

    public async Task<string> LinkAsync(string shopper, string? requestedUserId, CancellationToken ct)
    {
        var userId = requestedUserId?.Trim();
        if (string.IsNullOrEmpty(userId))
            throw new DebtManagerException(400, "userId is required.");
        if (userId.Length > 64)
            throw new DebtManagerException(400, "userId is not a Spinwheel user ID.");

        using (await _converge.TakeTurnAsync($"link:{shopper}", ct))
        {
            var mine = await _links.FindByShopperAsync(shopper, ct);
            if (mine is not null)
            {
                if (mine.SpinwheelUserId == userId) return userId; // a repeat of the same link is the success
                throw new DebtManagerException(409, "Your account is already linked to a different Spinwheel user.");
            }

            var theirs = await _links.FindBySpinwheelUserAsync(userId, ct);
            if (theirs is not null)
                throw new DebtManagerException(409, "This Spinwheel user is linked to another shopper.");

            // The id must be a user Spinwheel holds for this app.
            await _spinwheel.GetUserAsync(userId, "Spinwheel has no user with this ID.", ct);

            try
            {
                await _links.AddAsync(new SpinwheelLink(shopper, userId), CancellationToken.None);
            }
            catch (DbUpdateException)
            {
                // Another instance linked at the same moment: settle against what is stored now.
                var stored = await _links.FindByShopperAsync(shopper, CancellationToken.None);
                if (stored?.SpinwheelUserId == userId) return userId;
                throw new DebtManagerException(409, stored is null
                    ? "This Spinwheel user is linked to another shopper."
                    : "Your account is already linked to a different Spinwheel user.");
            }

            _logger.LogInformation("Shopper linked to Spinwheel user {SpinwheelUserId}", userId);
            return userId;
        }
    }

    // ================================================================ feature 1

    public async Task<DebtList> ListAsync(string shopper, CancellationToken ct)
    {
        var link = await RequireLinkAsync(shopper, ct);
        return await ReadListAsync(link.SpinwheelUserId, ct);
    }

    private async Task<DebtList> ReadListAsync(string userId, CancellationToken ct)
    {
        var profile = await ReadProfileAsync(userId, ct);
        var debts = DebtMapper.FromProfile(profile.Profile, _logger).Select(d => d.ToDto()).ToList();
        return new DebtList(debts, profile.Partial, profile.PartialReason);
    }

    private Task<SpinwheelProfile> ReadProfileAsync(string userId, CancellationToken ct) =>
        _spinwheel.GetUserAsync(userId, "Your linked Spinwheel user no longer exists at Spinwheel.", ct);

    // ================================================================ feature 2

    public async Task<DebtDto> SaveDetailsAsync(string shopper, string debtId, DebtDetailsInput? input, CancellationToken ct)
    {
        var link = await RequireLinkAsync(shopper, ct);
        var userId = link.SpinwheelUserId;

        var debts = DebtMapper.FromProfile((await ReadProfileAsync(userId, ct)).Profile, _logger);
        var debt = debts.FirstOrDefault(d => d.DebtId == debtId)
                   ?? throw new DebtManagerException(404, UnknownDebt);

        var (details, error) = DebtDetailsValidator.Validate(debt.Type, input);
        if (details is null) throw new DebtManagerException(400, error!);

        await WriteDetailsAsync(userId, debt, details, ct);

        var after = DebtMapper.FromProfile((await ReadProfileAsync(userId, ct)).Profile, _logger);
        return (after.FirstOrDefault(d => d.DebtId == debtId) ?? debt).ToDto();
    }

    /// <summary>
    /// One PATCH per (user, debt) at a time in this process. The PATCH sets values, so sending the same values again
    /// converges on the same record: an unknown outcome (dropped connection, timeout) is settled by sending them once more.
    /// </summary>
    private async Task WriteDetailsAsync(string userId, ResolvedDebt debt, ValidatedDetails details, CancellationToken ct)
    {
        using (await _converge.TakeTurnAsync($"details:{userId}:{debt.DebtId}", ct))
        {
            try
            {
                await _spinwheel.UpdateDetailsAsync(userId, debt, details);
            }
            catch (DebtManagerException ex) when (ex.UnknownOutcome)
            {
                _logger.LogWarning("Saving details for debt {DebtId} had an unknown outcome; sending the same values again", debt.DebtId);
                await _spinwheel.UpdateDetailsAsync(userId, debt, details);
            }
        }
    }

    // ================================================================ feature 3

    public async Task<IReadOnlyList<PayableResult>> MakePayableAsync(string shopper, IReadOnlyList<PayableEntry> entries,
        CancellationToken ct)
    {
        var link = await RequireLinkAsync(shopper, ct);
        var userId = link.SpinwheelUserId;

        var before = DebtMapper.FromProfile((await ReadProfileAsync(userId, ct)).Profile, _logger)
            .ToDictionary(d => d.DebtId);

        // A debt sent twice is saved once; every entry still gets its line.
        var outcomes = new Dictionary<string, (bool Saved, string? Reason)>();
        foreach (var entry in entries)
        {
            if (outcomes.ContainsKey(entry.DebtId)) continue;

            if (!before.TryGetValue(entry.DebtId, out var debt))
            {
                outcomes[entry.DebtId] = (false, UnknownDebt);
                continue;
            }

            var (details, error) = DebtDetailsValidator.Validate(debt.Type, entry.Details);
            if (details is null)
            {
                outcomes[entry.DebtId] = (false, error);
                continue;
            }

            try
            {
                await WriteDetailsAsync(userId, debt, details, ct);
                outcomes[entry.DebtId] = (true, null);
            }
            catch (DebtManagerException ex)
            {
                // Spinwheel rejected this debt's details (or could not be reached): the others still go ahead.
                outcomes[entry.DebtId] = (false, ex.UnknownOutcome
                    ? "Spinwheel could not confirm the details were saved. Please send them again."
                    : ex.Reason);
            }
        }

        var after = DebtMapper.FromProfile((await ReadProfileAsync(userId, ct)).Profile, _logger)
            .ToDictionary(d => d.DebtId);

        return entries
            .Select(e =>
            {
                var (saved, reason) = outcomes[e.DebtId];
                var canBePaid = after.TryGetValue(e.DebtId, out var d) && d.CanBePaid;
                return new PayableResult(e.DebtId, saved, reason, canBePaid);
            })
            .ToList();
    }

    // ================================================================ feature 4

    public async Task<DebtList> RefreshAsync(string shopper, CancellationToken aborted)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        deadline.CancelAfter(RefreshWait);

        var userId = (await RequireLinkAsync(shopper, aborted)).SpinwheelUserId;
        int target;

        try
        {
            // Decide and start under one turn per shopper, so two requests at once agree on one refresh.
            // The wait itself runs outside the turn.
            using (await _converge.TakeTurnAsync($"refresh:{shopper}", deadline.Token))
            {
                var link = await RequireLinkAsync(shopper, deadline.Token); // fresh: another request may have moved it on
                var latest = await FindLatestRefreshAsync(link, deadline.Token);

                if (latest.Response is not null && (IsRunning(latest.Response) || latest.Sequence > link.DeliveredRefresh))
                {
                    // A refresh is still running, or finished without the shopper having been answered: pick it up.
                    target = latest.Sequence;
                    _logger.LogInformation("Picking up balance refresh {ExtRequestId} for {SpinwheelUserId}",
                        SpinwheelGateway.RefreshId(userId, target), userId);
                }
                else
                {
                    var profile = await ReadProfileAsync(userId, deadline.Token);
                    var debts = DebtMapper.FromProfile(profile.Profile, _logger);
                    var eligible = debts.Where(d => d.RefreshEligible).Select(d => d.DebtId).ToList();

                    if (eligible.Count == 0)
                    {
                        if (latest.Response is not null && debts.Any(d => d.RefreshExhausted))
                        {
                            // Our own last refresh used up the allowance: its data is the freshest Spinwheel will give.
                            return new DebtList(debts.Select(d => d.ToDto()).ToList(), profile.Partial, profile.PartialReason);
                        }
                        if (debts.Any(d => d.RefreshExhausted))
                            throw new DebtManagerException(409, "There is nothing to refresh right now: Spinwheel does not allow another balance refresh for your debts yet.");
                        throw new DebtManagerException(409, "There is nothing to refresh: none of your debts supports a balance refresh.");
                    }

                    target = latest.Next;
                    await StartRefreshAsync(userId, target, eligible, deadline.Token);
                    await _links.RecordRefreshAsync(shopper, target, CancellationToken.None);
                }
            }

            await WaitForRefreshAsync(userId, target, deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !aborted.IsCancellationRequested)
        {
            _logger.LogWarning("Balance refresh for {SpinwheelUserId} was not ready within {Seconds} s", userId, RefreshWait.TotalSeconds);
            throw new DebtManagerException(409, "The balance refresh is still running. Send the request again to pick it up.");
        }

        var list = await ReadListAsync(userId, aborted);

        await _links.RecordDeliveredAsync(shopper, target, CancellationToken.None);
        return list;
    }

    private sealed record LatestRefresh(int Sequence, RefreshLiabilitiesResponse? Response, int Next);

    /// <summary>
    /// Finds the shopper's latest refresh at Spinwheel, starting from the stored hint and probing forward, so a refresh
    /// started by another instance (or before a restart lost the hint) is found rather than started again.
    /// </summary>
    private async Task<LatestRefresh> FindLatestRefreshAsync(SpinwheelLink link, CancellationToken ct)
    {
        var userId = link.SpinwheelUserId;
        var k = link.RefreshSequence;
        RefreshLiabilitiesResponse? latest = null;

        if (k > 0)
        {
            latest = await _spinwheel.FindRefreshAsync(userId, SpinwheelGateway.RefreshId(userId, k), ct);
            if (latest is null) return new LatestRefresh(0, null, k); // the hinted id was never used: use it next
        }

        for (var probes = 0; probes < MaxRefreshProbe; probes++)
        {
            var next = await _spinwheel.FindRefreshAsync(userId, SpinwheelGateway.RefreshId(userId, k + 1), ct);
            if (next is null) break;
            k++;
            latest = next;
        }

        if (k != link.RefreshSequence)
        {
            await _links.RecordRefreshAsync(link.ShopperName, k, CancellationToken.None);
        }
        return new LatestRefresh(k, latest, k + 1);
    }

    private Task<RefreshLiabilitiesResponse> StartRefreshAsync(string userId, int sequence, IReadOnlyList<string> cardIds,
        CancellationToken ct)
    {
        var extRequestId = SpinwheelGateway.RefreshId(userId, sequence);
        return _converge.Once(
            $"refresh-write:{userId}:{sequence}",
            find: token => _spinwheel.FindRefreshAsync(userId, extRequestId, token),
            write: _ => _spinwheel.StartRefreshAsync(userId, extRequestId, cardIds),
            // Refused (e.g. "already done"), throttled, or unknown: what Spinwheel holds under the id decides.
            mayHaveLanded: ex => ex is DebtManagerException d && (d.UnknownOutcome || (int?)d.ProviderStatus is >= 400 and < 500),
            ct);
    }

    private async Task WaitForRefreshAsync(string userId, int sequence, CancellationToken deadline)
    {
        var extRequestId = SpinwheelGateway.RefreshId(userId, sequence);
        while (true)
        {
            var status = await _spinwheel.FindRefreshAsync(userId, extRequestId, deadline);
            if (status is not null && !IsRunning(status))
            {
                var failed = status.Data.Count(t => t?.RefreshTransactionStatus == RefreshTransactionStatus.Failed);
                if (failed > 0)
                    _logger.LogWarning("Balance refresh {ExtRequestId}: {Failed} of {Total} transactions failed; earlier balances kept",
                        extRequestId, failed, status.Data.Count);
                return;
            }
            await Task.Delay(RefreshPollInterval, _time, deadline);
        }
    }

    /// <summary>Running until every transaction is COMPLETED or FAILED (an unknown status counts as running).</summary>
    private static bool IsRunning(RefreshLiabilitiesResponse response) =>
        response.Data.Any(t => t is null
                               || (t.RefreshTransactionStatus != RefreshTransactionStatus.Completed
                                   && t.RefreshTransactionStatus != RefreshTransactionStatus.Failed));

    // ================================================================ helpers

    private async Task<SpinwheelLink> RequireLinkAsync(string shopper, CancellationToken ct) =>
        await _links.FindByShopperAsync(shopper, ct)
        ?? throw DebtManagerException.NotLinked();
}
