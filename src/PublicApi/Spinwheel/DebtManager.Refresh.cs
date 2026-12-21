using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtManagerAggregate;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SpinwheelApi.Core.Exceptions;
using SpinwheelApi.Errors;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;
using SpinwheelApi.Requests.RealTimeData;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

public sealed partial class DebtManager
{
    private const string RefreshAction = "refresh your balances";

    public const string NothingToRefreshReason =
        "There is nothing to refresh: none of your debts supports a balance refresh right now.";

    public const string StillRunningReason =
        "Your balance refresh is still running at Spinwheel. Send the same request again shortly to get the result.";

    /// <summary>
    /// Feature 4. Joins the shopper's running refresh or starts one, and waits until Spinwheel's data is
    /// ready (60 s at most). 409 when nothing can be refreshed or the refresh is still running.
    /// </summary>
    public async Task<IReadOnlyList<DebtDto>> RefreshAsync(string buyerId, CancellationToken cancellationToken)
    {
        await _links.RequireAsync(buyerId, cancellationToken);

        var run = _flights.JoinOrStart($"refresh:{buyerId}", () => RunRefreshAsync(buyerId));
        RefreshOutcome outcome;
        try
        {
            // The run decides "still running" at 60 s; allow its final read of the debts on top of that.
            outcome = await run.WaitAsync(RefreshWindow + CallBudget + TimeSpan.FromSeconds(5), cancellationToken);
        }
        catch (TimeoutException)
        {
            throw DebtManagerException.Conflict(StillRunningReason);
        }

        if (outcome.Kind == RefreshOutcomeKind.StillRunning)
        {
            throw DebtManagerException.Conflict(StillRunningReason);
        }
        return outcome.Debts;
    }

    /// <summary>One refresh run for a shopper; runs in its own scope, not bound to any caller.</summary>
    private async Task<RefreshOutcome> RunRefreshAsync(string buyerId)
    {
        var deadline = _clock.GetUtcNow() + RefreshWindow;
        using var scope = _scopes.CreateScope();
        var links = scope.ServiceProvider.GetRequiredService<SpinwheelLinkStore>();
        var link = await links.RequireAsync(buyerId, CancellationToken.None);
        var userId = link.SpinwheelUserId;

        if (link.RefreshRequestId is { } storedId)
        {
            var rows = await FindRefreshAsync(userId, storedId);
            if (rows is not null)
            {
                if (!AllFinished(rows))
                {
                    _logger.LogInformation("Picking up running refresh {RefreshRequestId}", storedId);
                    return await AwaitRefreshAsync(userId, storedId, deadline);
                }

                var profile = await GetProfileAsync(userId, "load your debts", CancellationToken.None);
                var cards = RefreshableCardIds(profile);
                if (cards.Count == 0)
                {
                    if (IsCurrent(rows, link.RefreshRequestedOn))
                    {
                        // The refresh this request asks for was already carried out (a resend): same success.
                        return Finish(storedId, rows, profile);
                    }
                    throw DebtManagerException.Conflict(NothingToRefreshReason);
                }
                return await StartRefreshAsync(links, link, cards, deadline);
            }

            // Spinwheel never received the stored refresh: send it now, under the same id.
            var current = await GetProfileAsync(userId, "load your debts", CancellationToken.None);
            var refreshable = RefreshableCardIds(current);
            if (refreshable.Count == 0)
            {
                throw DebtManagerException.Conflict(NothingToRefreshReason);
            }
            return await SendRefreshAsync(userId, storedId, refreshable, deadline);
        }

        var fresh = await GetProfileAsync(userId, "load your debts", CancellationToken.None);
        var ids = RefreshableCardIds(fresh);
        if (ids.Count == 0)
        {
            throw DebtManagerException.Conflict(NothingToRefreshReason);
        }
        return await StartRefreshAsync(links, link, ids, deadline);
    }

    /// <summary>
    /// A debt supports a balance refresh when it is a credit card whose <c>realtimeBalance</c> capability is
    /// SUPPORTED: Spinwheel's refresh request takes a balance capability for credit cards only.
    /// </summary>
    internal static IReadOnlyList<string> RefreshableCardIds(UserProfile profile) =>
        (profile.CreditCards ?? Array.Empty<CreditCardResponse>())
            .Where(c => c is not null && c.Capabilities?.Data?.RealtimeBalance?.Availability == Availability.Supported)
            .Select(c => c.CreditCardId)
            .ToList();

    private async Task<RefreshOutcome> StartRefreshAsync(SpinwheelLinkStore links, SpinwheelLink link, IReadOnlyList<string> cardIds, DateTimeOffset deadline)
    {
        // The refresh's key is created once and stored before it is sent, so a repeat — even after a
        // restart — finds this refresh at Spinwheel instead of starting another.
        var requestId = Guid.NewGuid().ToString("N");
        await links.SaveRefreshAsync(link, requestId, _clock.GetUtcNow(), CancellationToken.None);
        _logger.LogInformation("Starting balance refresh {RefreshRequestId} for {CardCount} card(s)", requestId, cardIds.Count);
        return await SendRefreshAsync(link.SpinwheelUserId, requestId, cardIds, deadline);
    }

    private async Task<RefreshOutcome> SendRefreshAsync(string userId, string requestId, IReadOnlyList<string> cardIds, DateTimeOffset deadline)
    {
        var request = new RequestLiabilityRefreshRequest
        {
            UserId = userId,
            Body = new RefreshLiabilitiesRequest
            {
                ExtRequestId = requestId,
                CreditCards = cardIds.Select(id => new RefreshCreditCards
                {
                    Id = id,
                    Capabilities = new[] { CapabilityRefreshCreditCards.RealtimeBalance },
                }).ToList(),
            },
        };

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Bounded(ct => _client.RealTimeData.RequestLiabilityRefresh(request, cancellationToken: ct), CancellationToken.None);
                break;
            }
            catch (ApiException<RequestLiabilityRefreshError> ex)
            {
                var reason = SpinwheelErrors.Describe(ex.Error);
                // A refusal can mean the refresh already exists ("already done"): look before failing.
                if ((int)ex.StatusCode is >= 400 and < 500 && await FindRefreshAsync(userId, requestId) is not null)
                {
                    break;
                }
                LogSpinwheelError("RequestLiabilityRefresh", ex.StatusCode, reason);
                if (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    throw DebtManagerException.NotFound($"Spinwheel no longer knows your linked user: {reason}");
                }
                throw SpinwheelErrors.FromStatus(ex.StatusCode, reason, RefreshAction, ex);
            }
            catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
            {
                break; // accepted; only the answer was unreadable
            }
            catch (SdkConnectionException ex)
            {
                // Unknown outcome: the refresh may have landed. Look for it by its key.
                if (await FindRefreshAsync(userId, requestId) is not null)
                {
                    break;
                }
                if (attempt < 2)
                {
                    continue; // never landed: send it again under the same key
                }
                LogSdkFailure("RequestLiabilityRefresh", ex);
                throw SpinwheelErrors.FromSdk(ex, RefreshAction);
            }
            catch (SdkException ex)
            {
                LogSdkFailure("RequestLiabilityRefresh", ex);
                throw SpinwheelErrors.FromSdk(ex, RefreshAction);
            }
        }

        return await AwaitRefreshAsync(userId, requestId, deadline);
    }

    /// <summary>Polls the refresh until every transaction has finished or the window closes.</summary>
    private async Task<RefreshOutcome> AwaitRefreshAsync(string userId, string requestId, DateTimeOffset deadline)
    {
        Exception? lastFailure = null;
        var readOnce = false;
        while (true)
        {
            var remaining = deadline - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }
            try
            {
                var rows = await FindRefreshAsync(userId, requestId, remaining < CallBudget ? remaining : CallBudget);
                readOnce = true;
                if (rows is not null && AllFinished(rows))
                {
                    var profile = await GetProfileAsync(userId, "load your refreshed debts", CancellationToken.None);
                    return Finish(requestId, rows, profile);
                }
            }
            catch (DebtManagerException ex) when (ex.StatusCode == SpinwheelErrors.FailedDependency || ex.StatusCode == 429)
            {
                lastFailure = ex; // transient: keep polling until the window closes
            }

            if (_clock.GetUtcNow() + RefreshPollInterval >= deadline)
            {
                break;
            }
            await Task.Delay(RefreshPollInterval, _clock);
        }

        if (!readOnce && lastFailure is DebtManagerException failure)
        {
            throw failure;
        }
        _logger.LogWarning("Balance refresh {RefreshRequestId} not ready within {Window}", requestId, RefreshWindow);
        return RefreshOutcome.StillRunning;
    }

    /// <summary>The refresh's transactions, or null when Spinwheel has no refresh with that key.</summary>
    private async Task<IReadOnlyList<RefreshLiabilitiesTransaction>?> FindRefreshAsync(string userId, string requestId, TimeSpan? budget = null)
    {
        try
        {
            var response = await Bounded(ct => _client.RealTimeData.GetRefreshStatus(
                new GetRefreshStatusRequest { UserId = userId, ExtRequestId = requestId }, cancellationToken: ct),
                CancellationToken.None, budget);
            return response.Data?.Where(r => r is not null).ToList() ?? new List<RefreshLiabilitiesTransaction>();
        }
        catch (ApiException<GetRefreshStatusError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<GetRefreshStatusError> ex)
        {
            var reason = SpinwheelErrors.Describe(ex.Error);
            LogSpinwheelError("GetRefreshStatus", ex.StatusCode, reason);
            throw SpinwheelErrors.FromStatus(ex.StatusCode, reason, "check your balance refresh", ex);
        }
        catch (SdkException ex)
        {
            LogSdkFailure("GetRefreshStatus", ex);
            throw SpinwheelErrors.FromSdk(ex, "check your balance refresh");
        }
    }

    /// <summary>Every transaction COMPLETED or FAILED (an unknown status counts as still running).</summary>
    private static bool AllFinished(IReadOnlyList<RefreshLiabilitiesTransaction> rows) =>
        rows.All(r => r.RefreshTransactionStatus == RefreshTransactionStatus.Completed
                      || r.RefreshTransactionStatus == RefreshTransactionStatus.Failed);

    private static bool AnyCompleted(IReadOnlyList<RefreshLiabilitiesTransaction> rows) =>
        rows.Any(r => r.RefreshTransactionStatus == RefreshTransactionStatus.Completed);

    /// <summary>A finished refresh still stands for "up to date" until its cards may be refreshed again.</summary>
    private bool IsCurrent(IReadOnlyList<RefreshLiabilitiesTransaction> rows, DateTimeOffset? requestedOn)
    {
        if (!AnyCompleted(rows))
        {
            return false;
        }
        var nextEligible = rows.Where(r => r.NextEligibleRefreshOn is not null).Select(r => r.NextEligibleRefreshOn!.Value).ToList();
        var now = _clock.GetUtcNow();
        if (nextEligible.Count > 0)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds((long)nextEligible.Max()) > now;
        }
        return requestedOn is { } on && now - on < RefreshCurrentFallback;
    }

    private RefreshOutcome Finish(string requestId, IReadOnlyList<RefreshLiabilitiesTransaction> rows, UserProfile profile)
    {
        if (rows.Count > 0 && !AnyCompleted(rows))
        {
            _logger.LogWarning("Balance refresh {RefreshRequestId} failed for every card", requestId);
            throw new DebtManagerException(422, "Spinwheel could not refresh any of your balances. Try again later.");
        }
        var failed = rows.Count(r => r.RefreshTransactionStatus == RefreshTransactionStatus.Failed);
        if (failed > 0)
        {
            _logger.LogWarning("Balance refresh {RefreshRequestId}: {Failed} card(s) kept their earlier balance", requestId, failed);
        }
        return RefreshOutcome.Ready(Debts(profile));
    }
}
