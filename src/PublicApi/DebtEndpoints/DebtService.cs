using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtManagerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>Serialises link changes so two requests cannot link the same Spinwheel user (or shopper) twice.</summary>
public sealed class DebtLinkGate
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
}

/// <summary>
/// The debt manager's operations. Every operation works on the Spinwheel user linked to the calling shopper,
/// so a shopper only ever sees and changes their own debts.
/// </summary>
public class DebtService
{
    public const int MaxDebtsPerPayableRequest = 50;

    private readonly IRepository<SpinwheelUserLink> _links;
    private readonly SpinwheelClient _spinwheel;
    private readonly BalanceRefreshCoordinator _refreshes;
    private readonly DebtLinkGate _linkGate;
    private readonly TimeProvider _time;
    private readonly ILogger<DebtService> _logger;

    public DebtService(IRepository<SpinwheelUserLink> links, SpinwheelClient spinwheel, BalanceRefreshCoordinator refreshes,
        DebtLinkGate linkGate, TimeProvider time, ILogger<DebtService> logger)
    {
        _links = links;
        _spinwheel = spinwheel;
        _refreshes = refreshes;
        _linkGate = linkGate;
        _time = time;
        _logger = logger;
    }

    /// <summary>Links the shopper to their Spinwheel user. Linking the same user again succeeds (safe to retry).</summary>
    public async Task<SpinwheelUserLink> LinkAsync(string buyerId, string? userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId) || !Guid.TryParse(userId.Trim(), out var parsed))
        {
            throw new DebtManagerException(400, "userId is required and must be a Spinwheel user ID (a UUID).");
        }

        var spinwheelUserId = parsed.ToString("D");

        // Cheap answers first (a retry of an earlier link, or a conflict) without calling Spinwheel.
        var existing = await CheckLinkableAsync(buyerId, spinwheelUserId, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            await _spinwheel.GetUserAsync(spinwheelUserId, cancellationToken);
        }
        catch (SpinwheelException ex) when (ex.IsNotFound)
        {
            throw new DebtManagerException(404, $"Spinwheel has no user with ID {spinwheelUserId}.");
        }

        // Only the check-and-insert is serialised, so a slow Spinwheel call never holds up other shoppers.
        await _linkGate.Gate.WaitAsync(cancellationToken);
        try
        {
            existing = await CheckLinkableAsync(buyerId, spinwheelUserId, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            var link = new SpinwheelUserLink(buyerId, spinwheelUserId, _time.GetUtcNow().UtcDateTime);
            try
            {
                // Saved even if the caller stops waiting: Spinwheel already confirmed the user.
                await _links.AddAsync(link, CancellationToken.None);
            }
            catch (DbUpdateException)
            {
                // Another app instance linked concurrently (unique index); answer as if we had seen it first.
                _logger.LogWarning("Concurrent link for Spinwheel user {SpinwheelUserId}; re-checking.", spinwheelUserId);
                var winner = await CheckLinkableAsync(buyerId, spinwheelUserId, CancellationToken.None);
                if (winner is null)
                {
                    throw;
                }

                return winner;
            }

            _logger.LogInformation("Linked a shopper to Spinwheel user {SpinwheelUserId}.", spinwheelUserId);
            return link;
        }
        finally
        {
            _linkGate.Gate.Release();
        }
    }

    /// <summary>
    /// Returns the shopper's existing link to this Spinwheel user, null when the link can be created,
    /// and throws 409 when the shopper or the Spinwheel user is already linked elsewhere.
    /// </summary>
    private async Task<SpinwheelUserLink?> CheckLinkableAsync(string buyerId, string spinwheelUserId, CancellationToken cancellationToken)
    {
        var existing = await _links.FirstOrDefaultAsync(new SpinwheelUserLinkByBuyerSpecification(buyerId), cancellationToken);
        if (existing is not null)
        {
            return existing.SpinwheelUserId == spinwheelUserId
                ? existing
                : throw new DebtManagerException(409, "Your account is already linked to a different Spinwheel user.");
        }

        var takenBy = await _links.FirstOrDefaultAsync(new SpinwheelUserLinkBySpinwheelUserSpecification(spinwheelUserId), cancellationToken);
        if (takenBy is not null)
        {
            throw new DebtManagerException(409, "This Spinwheel user is already linked to another shopper.");
        }

        return null;
    }

    public async Task<List<DebtDto>> GetDebtsAsync(string buyerId, CancellationToken cancellationToken)
    {
        var link = await RequireLinkAsync(buyerId, cancellationToken);
        var user = await GetLinkedUserAsync(link, cancellationToken);
        return DebtMapper.ToDtos(user);
    }

    public async Task<DebtDto> SaveDetailsAsync(string buyerId, string debtId, DebtDetailsRequest details, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(debtId))
        {
            throw new DebtManagerException(400, "debtId is required.");
        }

        var link = await RequireLinkAsync(buyerId, cancellationToken);
        var user = await GetLinkedUserAsync(link, cancellationToken);
        var debt = DebtMapper.Find(user, debtId.Trim())
            ?? throw new DebtManagerException(404, $"Spinwheel does not know a debt with ID {debtId.Trim()} for your linked Spinwheel user.");

        object body;
        try
        {
            body = DebtDetailsTranslator.BuildUpdateBody(debt.Kind, details);
        }
        catch (DebtDetailsValidationException ex)
        {
            throw new DebtManagerException(400, ex.Message);
        }

        try
        {
            await _spinwheel.UpdateLiabilityAsync(debt.Kind, link.SpinwheelUserId, debt.DebtId, body, cancellationToken);
        }
        catch (SpinwheelException ex) when (ex.IsNotFound)
        {
            throw new DebtManagerException(404, $"Spinwheel does not know debt {debt.DebtId}: {ex.Reason}");
        }
        catch (SpinwheelException ex) when (ex.IsRejection)
        {
            throw new DebtManagerException(422, $"Spinwheel rejected the account details: {ex.Reason}");
        }

        _logger.LogInformation("Saved account details for Spinwheel {Kind} {DebtId}.", debt.Kind, debt.DebtId);

        var refreshed = await GetLinkedUserAsync(link, cancellationToken);
        return DebtMapper.ToDto(DebtMapper.Find(refreshed, debt.DebtId) ?? debt);
    }

    /// <summary>
    /// Saves each debt's details independently, then asks Spinwheel which debts can now be paid.
    /// A rejection for one debt is reported against that debt and does not stop the others.
    /// </summary>
    public async Task<List<PayableDebtResult>> MakePayableAsync(string buyerId, IReadOnlyList<PayableDebtRequest> debts,
        CancellationToken cancellationToken)
    {
        if (debts.Count == 0)
        {
            throw new DebtManagerException(400, "Send at least one debt, each with its debtId and account details.");
        }

        if (debts.Count > MaxDebtsPerPayableRequest)
        {
            throw new DebtManagerException(400, $"Send at most {MaxDebtsPerPayableRequest} debts in one request.");
        }

        var link = await RequireLinkAsync(buyerId, cancellationToken);
        var user = await GetLinkedUserAsync(link, cancellationToken);

        var results = new List<PayableDebtResult>(debts.Count);
        foreach (var request in debts)
        {
            var debtId = request?.DebtId?.Trim() ?? string.Empty;
            var result = new PayableDebtResult { DebtId = debtId };
            results.Add(result);

            if (request is null || debtId.Length == 0)
            {
                result.Reason = "debtId is required.";
                continue;
            }

            var debt = DebtMapper.Find(user, debtId);
            if (debt is null)
            {
                result.Reason = "Spinwheel does not know this debt for your linked Spinwheel user.";
                continue;
            }

            result.DebtId = debt.DebtId;
            try
            {
                var body = DebtDetailsTranslator.BuildUpdateBody(debt.Kind, request);
                await _spinwheel.UpdateLiabilityAsync(debt.Kind, link.SpinwheelUserId, debt.DebtId, body, cancellationToken);
                result.Saved = true;
            }
            catch (DebtDetailsValidationException ex)
            {
                result.Reason = ex.Message;
            }
            catch (SpinwheelException ex) when (ex.IsNotFound)
            {
                result.Reason = $"Spinwheel does not know this debt: {ex.Reason}";
            }
            catch (SpinwheelException ex) when (ex.IsRejection)
            {
                result.Reason = $"Spinwheel rejected the account details: {ex.Reason}";
            }
            catch (SpinwheelException ex)
            {
                result.Reason = $"The account details could not be saved with Spinwheel: {ex.Reason}";
            }
        }

        var after = await GetLinkedUserAsync(link, cancellationToken);
        foreach (var result in results)
        {
            var debt = result.DebtId.Length == 0 ? null : DebtMapper.Find(after, result.DebtId);
            result.CanBePaid = debt is not null && DebtMapper.CanBePaid(debt.Liability);
        }

        return results;
    }

    /// <summary>Refreshes balances (or picks up the refresh already running) and answers with fresh debts.</summary>
    public async Task<List<DebtDto>> RefreshAsync(string buyerId, CancellationToken cancellationToken)
    {
        var link = await RequireLinkAsync(buyerId, cancellationToken);

        BalanceRefreshResult result;
        try
        {
            result = await _refreshes.RefreshAsync(buyerId, link.SpinwheelUserId, cancellationToken);
        }
        catch (SpinwheelException ex) when (ex.IsNotFound)
        {
            throw new DebtManagerException(404, $"Spinwheel no longer has your linked Spinwheel user: {ex.Reason}");
        }
        catch (SpinwheelException ex) when (ex.IsRejection)
        {
            throw new DebtManagerException(409, $"Spinwheel would not start a balance refresh: {ex.Reason}");
        }

        return result switch
        {
            BalanceRefreshResult.Ready => DebtMapper.ToDtos(await GetLinkedUserAsync(link, cancellationToken)),
            BalanceRefreshResult.StillRunning => throw new DebtManagerException(409,
                "The balance refresh is still running. Ask again to pick up the same refresh."),
            BalanceRefreshResult.Failed => throw new DebtManagerException(424,
                "Spinwheel could not refresh any of your balances. Ask again to start a new refresh."),
            _ => throw new DebtManagerException(424,
                "Spinwheel did not finish the balance refresh. Ask again to start a new refresh.")
        };
    }

    private async Task<SpinwheelUserLink> RequireLinkAsync(string buyerId, CancellationToken cancellationToken)
    {
        return await _links.FirstOrDefaultAsync(new SpinwheelUserLinkByBuyerSpecification(buyerId), cancellationToken)
            ?? throw new DebtManagerException(409, "Link your Spinwheel user first (PUT /api/debts/link with your userId).");
    }

    private async Task<SpinwheelUser> GetLinkedUserAsync(SpinwheelUserLink link, CancellationToken cancellationToken)
    {
        try
        {
            return await _spinwheel.GetUserAsync(link.SpinwheelUserId, cancellationToken);
        }
        catch (SpinwheelException ex) when (ex.IsNotFound)
        {
            throw new DebtManagerException(404, $"Spinwheel no longer has your linked Spinwheel user: {ex.Reason}");
        }
    }
}
