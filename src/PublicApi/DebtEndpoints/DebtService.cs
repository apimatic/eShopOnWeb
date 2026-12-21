using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class PayableDebtItem : DebtDetailsDto
{
    public string? DebtId { get; set; }
}

public class PayableDebtResult
{
    public string DebtId { get; set; } = string.Empty;
    public bool Saved { get; set; }
    public string? Reason { get; set; }
    public bool CanBePaid { get; set; }
    public List<string> Missing { get; set; } = new();
}

/// <summary>
/// The debt manager: links a shopper to their Spinwheel user and works on that user's debts through Spinwheel.
/// Nothing about the debts is stored locally; Spinwheel is the source of truth for every answer.
/// </summary>
public class DebtService
{
    public static readonly TimeSpan RefreshWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RefreshPollInterval = TimeSpan.FromSeconds(2);
    /// <summary>How long a refresh Spinwheel does not (yet) know about is given before it is considered lost.</summary>
    private static readonly TimeSpan RefreshStartGrace = TimeSpan.FromMinutes(2);
    /// <summary>A refresh still running after this long is abandoned and a new one is started.</summary>
    private static readonly TimeSpan RefreshMaxAge = TimeSpan.FromMinutes(30);
    private const int MaxPayableDebts = 100;

    public const string NothingToRefreshReason =
        "There is nothing to refresh: none of your debts supports a balance refresh at Spinwheel right now.";
    public const string RefreshRunningReason =
        "Your balance refresh is still running at Spinwheel. Ask again shortly; the next request picks up this refresh.";

    private readonly SpinwheelClient _spinwheel;
    private readonly ISpinwheelLinkRepository _links;
    private readonly ILogger<DebtService> _logger;

    public DebtService(SpinwheelClient spinwheel, ISpinwheelLinkRepository links, ILogger<DebtService> logger)
    {
        _spinwheel = spinwheel;
        _links = links;
        _logger = logger;
    }

    // ---------------------------------------------------------------- link

    public async Task<SpinwheelLink> LinkAsync(string buyerId, string? userId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userId) || !Guid.TryParse(userId.Trim(), out var parsed))
        {
            throw new DebtRequestException(400, "userId must be your Spinwheel user ID (a UUID).");
        }
        var spinwheelUserId = parsed.ToString("D");

        var existing = await _links.GetByBuyerIdAsync(buyerId, ct);
        if (existing != null)
        {
            return SameUserOrConflict(existing, spinwheelUserId);
        }

        var linkedElsewhere = await _links.GetBySpinwheelUserIdAsync(spinwheelUserId, ct);
        if (linkedElsewhere != null)
        {
            throw new DebtRequestException(409, "This Spinwheel user is already linked to another shopper.");
        }

        try
        {
            await _spinwheel.GetUserAsync(spinwheelUserId, ct);
        }
        catch (SpinwheelException ex) when (ex.IsNotFound)
        {
            throw new DebtRequestException(404, $"Spinwheel has no user with ID {spinwheelUserId}.");
        }
        catch (SpinwheelException ex)
        {
            throw Translate(ex, "Spinwheel could not confirm the user");
        }

        var link = new SpinwheelLink(buyerId, spinwheelUserId, DateTimeOffset.UtcNow);
        if (await _links.TryAddAsync(link, ct))
        {
            _logger.LogInformation("Shopper linked to Spinwheel user {SpinwheelUserId}", spinwheelUserId);
            return link;
        }

        // A concurrent request (such as a retry) linked first; answer as if this one had.
        existing = await _links.GetByBuyerIdAsync(buyerId, ct);
        if (existing != null)
        {
            return SameUserOrConflict(existing, spinwheelUserId);
        }
        throw new DebtRequestException(409, "This Spinwheel user is already linked to another shopper.");
    }

    private static SpinwheelLink SameUserOrConflict(SpinwheelLink existing, string spinwheelUserId)
    {
        if (string.Equals(existing.SpinwheelUserId, spinwheelUserId, StringComparison.OrdinalIgnoreCase))
        {
            return existing;
        }
        throw new DebtRequestException(409,
            $"You already linked Spinwheel user {existing.SpinwheelUserId}; a shopper links their Spinwheel user once.");
    }

    // ---------------------------------------------------------------- debts

    public async Task<IReadOnlyList<DebtDto>> GetDebtsAsync(string buyerId, CancellationToken ct)
    {
        var link = await RequireLinkAsync(buyerId, ct);
        var profile = await GetProfileAsync(link, ct);
        return DebtProfileMapper.ReadDebts(profile).Select(DebtProfileMapper.ToDto).ToList();
    }

    // ---------------------------------------------------------------- account details

    public async Task<DebtDto> SaveDetailsAsync(string buyerId, string debtId, DebtDetailsDto? input, CancellationToken ct)
    {
        var (details, error) = DebtDetails.Parse(input);
        if (details == null)
        {
            throw new DebtRequestException(400, error!);
        }

        var link = await RequireLinkAsync(buyerId, ct);
        var profile = await GetProfileAsync(link, ct);
        var debt = DebtProfileMapper.Find(profile, debtId)
            ?? throw new DebtRequestException(404, UnknownDebtReason(debtId));

        var notAccepted = details.CheckAcceptedBy(debt.Kind);
        if (notAccepted != null)
        {
            throw new DebtRequestException(400, notAccepted);
        }

        try
        {
            await _spinwheel.UpdateDebtAsync(debt.Kind, link.SpinwheelUserId, debt.DebtId, details.ToSpinwheelBody(debt.Kind), ct);
        }
        catch (SpinwheelException ex) when (ex.IsNotFound)
        {
            throw new DebtRequestException(404, UnknownDebtReason(debtId));
        }
        catch (SpinwheelException ex)
        {
            throw Translate(ex, "Spinwheel did not save the account details");
        }

        var updated = DebtProfileMapper.Find(await GetProfileAsync(link, ct), debt.DebtId)
            ?? throw new DebtRequestException(404, UnknownDebtReason(debtId));
        return DebtProfileMapper.ToDto(updated);
    }

    // ---------------------------------------------------------------- make payable

    public async Task<IReadOnlyList<PayableDebtResult>> MakePayableAsync(string buyerId, IReadOnlyList<PayableDebtItem>? items,
        CancellationToken ct)
    {
        if (items == null || items.Count == 0)
        {
            throw new DebtRequestException(400, "Send the debts to make payable, each with its debtId.");
        }
        if (items.Count > MaxPayableDebts)
        {
            throw new DebtRequestException(400, $"Send at most {MaxPayableDebts} debts at a time.");
        }
        if (items.Any(i => i == null || string.IsNullOrWhiteSpace(i.DebtId)))
        {
            throw new DebtRequestException(400, "Every debt needs its debtId.");
        }
        var duplicate = items.GroupBy(i => i.DebtId!.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null)
        {
            throw new DebtRequestException(400, $"Debt {duplicate.Key} is listed more than once; send each debt once.");
        }

        var link = await RequireLinkAsync(buyerId, ct);
        var profile = await GetProfileAsync(link, ct);

        var results = items.Select(i => new PayableDebtResult { DebtId = i.DebtId!.Trim() }).ToArray();

        await Parallel.ForEachAsync(Enumerable.Range(0, items.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (index, token) =>
            {
                var result = results[index];
                result.Reason = await SaveOneAsync(link, profile, result.DebtId, items[index], token);
                result.Saved = result.Reason == null;
            });

        // Ask Spinwheel which debts can be paid now that the details are saved.
        var refreshed = await GetProfileAsync(link, ct);
        foreach (var result in results)
        {
            var debt = DebtProfileMapper.Find(refreshed, result.DebtId);
            if (debt != null)
            {
                result.DebtId = debt.DebtId;
                result.CanBePaid = DebtProfileMapper.CanBePaid(debt.Liability);
                result.Missing = DebtProfileMapper.Missing(debt.Liability).ToList();
            }
        }
        return results;
    }

    /// <summary>Saves one debt's details; returns why they were not saved, or null when they were.</summary>
    private async Task<string?> SaveOneAsync(SpinwheelLink link, JsonObject profile, string debtId, DebtDetailsDto input,
        CancellationToken ct)
    {
        var (details, error) = DebtDetails.Parse(input);
        if (details == null) return error;

        var debt = DebtProfileMapper.Find(profile, debtId);
        if (debt == null) return UnknownDebtReason(debtId);

        var notAccepted = details.CheckAcceptedBy(debt.Kind);
        if (notAccepted != null) return notAccepted;

        try
        {
            await _spinwheel.UpdateDebtAsync(debt.Kind, link.SpinwheelUserId, debt.DebtId, details.ToSpinwheelBody(debt.Kind), ct);
            return null;
        }
        catch (SpinwheelException ex) when (ex.IsNotFound)
        {
            return UnknownDebtReason(debtId);
        }
        catch (SpinwheelException ex)
        {
            return Translate(ex, "Spinwheel did not save the account details").Reason;
        }
    }

    // ---------------------------------------------------------------- refresh balances

    public async Task<IReadOnlyList<DebtDto>> RefreshAsync(string buyerId, CancellationToken requestAborted)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(RefreshWait);
        var ct = budget.Token;
        var deadline = DateTimeOffset.UtcNow + RefreshWait;
        var refreshKnown = false;

        try
        {
            var link = await RequireLinkAsync(buyerId, ct);

            for (var round = 0; round < 3; round++)
            {
                if (link.HasPendingRefresh && DateTimeOffset.UtcNow - link.PendingRefreshStartedOn > RefreshMaxAge)
                {
                    _logger.LogWarning("Abandoning balance refresh {ExtRequestId} that ran past {MaxAge}",
                        link.PendingRefreshRequestId, RefreshMaxAge);
                    await ReleaseRefreshAsync(buyerId, link.PendingRefreshRequestId!);
                    link = await RequireLinkAsync(buyerId, ct);
                    continue;
                }

                string extRequestId;
                DateTimeOffset startedOn;
                JsonArray? transactions = null;

                if (link.HasPendingRefresh)
                {
                    // Pick up the refresh an earlier request started rather than starting another.
                    extRequestId = link.PendingRefreshRequestId!;
                    startedOn = link.PendingRefreshStartedOn ?? DateTimeOffset.UtcNow;
                }
                else
                {
                    var profile = await GetProfileAsync(link, ct);
                    var cardIds = DebtProfileMapper.ReadDebts(profile)
                        .Where(DebtProfileMapper.SupportsBalanceRefresh)
                        .Select(d => d.DebtId)
                        .ToList();
                    if (cardIds.Count == 0)
                    {
                        throw new DebtRequestException(409, NothingToRefreshReason);
                    }

                    extRequestId = $"eshop-{Guid.NewGuid():N}";
                    startedOn = DateTimeOffset.UtcNow;
                    var expectedVersion = link.Version;
                    link.StartRefresh(extRequestId, startedOn);
                    if (!await _links.TryUpdateAsync(link, expectedVersion, ct))
                    {
                        // Another request for this shopper started a refresh first; pick that one up.
                        link = await RequireLinkAsync(buyerId, ct);
                        continue;
                    }

                    refreshKnown = true;
                    try
                    {
                        transactions = await _spinwheel.RequestBalanceRefreshAsync(link.SpinwheelUserId, extRequestId, cardIds, ct);
                        _logger.LogInformation("Requested balance refresh {ExtRequestId} for {Count} credit card(s)",
                            extRequestId, cardIds.Count);
                    }
                    catch (SpinwheelException ex) when (ex.StatusCode is >= 400 and < 500)
                    {
                        await ReleaseRefreshAsync(buyerId, extRequestId);
                        throw Translate(ex, "Spinwheel did not start the balance refresh");
                    }
                    catch (SpinwheelException ex)
                    {
                        // No clear answer: the refresh may have started. Polling its extRequestId tells.
                        _logger.LogWarning("Balance refresh {ExtRequestId} request got no clear answer: {Reason}",
                            extRequestId, ex.Reason);
                    }
                }

                refreshKnown = true;
                var outcome = await WaitForRefreshAsync(link.SpinwheelUserId, extRequestId, startedOn, transactions, deadline, ct);

                if (outcome.State == RefreshState.Lost)
                {
                    _logger.LogWarning("Spinwheel does not know balance refresh {ExtRequestId}; starting again", extRequestId);
                    await ReleaseRefreshAsync(buyerId, extRequestId);
                    link = await RequireLinkAsync(buyerId, ct);
                    continue;
                }

                if (outcome.State == RefreshState.Running)
                {
                    throw new DebtRequestException(409, RefreshRunningReason);
                }

                await ReleaseRefreshAsync(buyerId, extRequestId);
                if (outcome.AllFailed)
                {
                    throw new DebtRequestException(409,
                        "Spinwheel could not get fresh balances from your lenders this time; your last known balances are unchanged. Try again later.");
                }

                var fresh = await GetProfileAsync(link, requestAborted);
                return DebtProfileMapper.ReadDebts(fresh).Select(DebtProfileMapper.ToDto).ToList();
            }

            throw new DebtRequestException(409, RefreshRunningReason);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            // The 60 second budget ran out.
            throw refreshKnown
                ? new DebtRequestException(409, RefreshRunningReason)
                : new DebtRequestException(424, "Spinwheel did not answer in time, so no balance refresh was started. Try again.");
        }
    }

    private enum RefreshState { Done, Running, Lost }

    private sealed record RefreshOutcome(RefreshState State, bool AllFailed = false);

    private async Task<RefreshOutcome> WaitForRefreshAsync(string userId, string extRequestId, DateTimeOffset startedOn,
        JsonArray? transactions, DateTimeOffset deadline, CancellationToken ct)
    {
        var pollNow = transactions == null;
        while (true)
        {
            if (transactions is { Count: > 0 } && transactions.All(IsFinished))
            {
                var allFailed = transactions.All(t => DebtProfileMapper.Text(t?["refreshTransactionStatus"]) == "FAILED");
                return new RefreshOutcome(RefreshState.Done, allFailed);
            }

            if (!pollNow)
            {
                var remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero) return new RefreshOutcome(RefreshState.Running);
                await Task.Delay(remaining < RefreshPollInterval ? remaining : RefreshPollInterval, ct);
            }
            pollNow = false;

            try
            {
                var polled = await _spinwheel.GetBalanceRefreshAsync(userId, extRequestId, ct);
                if (polled == null || polled.Count == 0)
                {
                    if (DateTimeOffset.UtcNow - startedOn > RefreshStartGrace) return new RefreshOutcome(RefreshState.Lost);
                    continue;
                }
                transactions = polled;
            }
            catch (SpinwheelException ex) when (ex.StatusCode is null or >= 500 or 429)
            {
                // Transient trouble at Spinwheel: keep the refresh and try again until the deadline.
                _logger.LogWarning("Polling balance refresh {ExtRequestId} failed: {Reason}", extRequestId, ex.Reason);
            }
            catch (SpinwheelException ex)
            {
                throw Translate(ex, "Spinwheel could not report on the balance refresh");
            }
        }
    }

    private static bool IsFinished(JsonNode? transaction) =>
        DebtProfileMapper.Text(transaction?["refreshTransactionStatus"]) is "COMPLETED" or "FAILED";

    /// <summary>Forgets the shopper's pending refresh if it is still <paramref name="extRequestId"/>.</summary>
    private async Task ReleaseRefreshAsync(string buyerId, string extRequestId)
    {
        // Not tied to the request: the shopper's state must be cleaned up even if the app stopped waiting.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var link = await _links.GetByBuyerIdAsync(buyerId, CancellationToken.None);
            if (link == null || link.PendingRefreshRequestId != extRequestId) return;
            var expected = link.Version;
            link.ClearRefresh();
            if (await _links.TryUpdateAsync(link, expected, CancellationToken.None)) return;
        }
    }

    // ---------------------------------------------------------------- helpers

    private async Task<SpinwheelLink> RequireLinkAsync(string buyerId, CancellationToken ct) =>
        await _links.GetByBuyerIdAsync(buyerId, ct)
        ?? throw new DebtRequestException(409,
            "You have not linked your Spinwheel user yet. Link it first with PUT /api/debts/link and your Spinwheel userId.");

    private async Task<JsonObject> GetProfileAsync(SpinwheelLink link, CancellationToken ct)
    {
        try
        {
            return await _spinwheel.GetUserAsync(link.SpinwheelUserId, ct);
        }
        catch (SpinwheelException ex) when (ex.IsNotFound)
        {
            throw new DebtRequestException(404, $"Spinwheel no longer has your linked user {link.SpinwheelUserId}.");
        }
        catch (SpinwheelException ex)
        {
            throw Translate(ex, "Spinwheel could not provide your debts");
        }
    }

    private static string UnknownDebtReason(string debtId) =>
        $"Spinwheel does not know a debt with ID {debtId} for your Spinwheel user.";

    /// <summary>
    /// Turns a Spinwheel failure into a 4xx answer for the shopper app. Spinwheel's own client errors keep their status;
    /// anything that is Spinwheel's or the app's configuration's fault becomes 424 Failed Dependency.
    /// </summary>
    internal static DebtRequestException Translate(SpinwheelException ex, string context)
    {
        var status = ex.StatusCode switch
        {
            400 or 404 or 409 or 422 or 429 => ex.StatusCode.Value,
            401 or 403 => 424,
            >= 400 and < 500 => 400,
            _ => 424
        };

        var detail = ex.StatusCode switch
        {
            401 => "Spinwheel rejected the debt manager's credentials.",
            403 => $"Spinwheel does not allow the debt manager to do this ({ex.Reason}).",
            429 => $"Spinwheel is receiving too many requests ({ex.Reason}). Try again shortly.",
            null => ex.Reason,
            >= 500 => $"Spinwheel had a problem ({ex.Reason}). Try again shortly.",
            _ => ex.Reason
        };

        return new DebtRequestException(status, $"{context}: {detail}");
    }
}
