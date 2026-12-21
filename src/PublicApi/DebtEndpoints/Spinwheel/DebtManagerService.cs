using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;
using Microsoft.Extensions.Logging;
using SpinwheelApi;
using SpinwheelApi.Core.Exceptions;
using SpinwheelApi.Errors;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;
using SpinwheelApi.Requests.RealTimeData;
using SpinwheelApi.Requests.UserManagement;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

public sealed class DebtManagerService : IDebtManagerService
{
    // How long a /refresh request waits for balance data before answering 409 "still running".
    private static readonly TimeSpan RefreshReadyBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RefreshPollInterval = TimeSpan.FromSeconds(2);

    private static readonly Regex ExpiryPattern = new(@"^(0[1-9]|1[0-2])/([0-9]{4})$", RegexOptions.Compiled);
    private static readonly Regex ZipPattern = new(@"^[0-9]{5}$", RegexOptions.Compiled);

    private readonly SpinwheelApiClient _client;
    private readonly IRepository<SpinwheelUserLink> _links;
    private readonly RefreshLockRegistry _refreshLocks;
    private readonly ILogger<DebtManagerService> _logger;

    public DebtManagerService(
        SpinwheelApiClient client,
        IRepository<SpinwheelUserLink> links,
        RefreshLockRegistry refreshLocks,
        ILogger<DebtManagerService> logger)
    {
        _client = client;
        _links = links;
        _refreshLocks = refreshLocks;
        _logger = logger;
    }

    // ---------------------------------------------------------------- Link

    public async Task LinkAsync(string eShopUserName, string spinwheelUserId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(spinwheelUserId))
            throw new DebtManagerException(400, "A Spinwheel userId is required.");

        spinwheelUserId = spinwheelUserId.Trim();

        // Confirm Spinwheel knows this user before persisting the link.
        try
        {
            await _client.UserManagement.GetUser(new GetUserRequest { UserId = spinwheelUserId }, cancellationToken: ct);
        }
        catch (ApiException<GetUserError> ex)
        {
            if (ex.Error.TryGetNotFoundResponse(out var nf))
                throw new DebtManagerException(400, ReasonOr("That Spinwheel user could not be found.", nf.Status.Desc, nf.Status.AdditionalProperties));
            if (ex.Error.TryGetBadRequestResponse(out var br))
                throw new DebtManagerException(400, ReasonOr("That Spinwheel userId was rejected.", br.Status.Desc, br.Status.AdditionalProperties));
            throw ToProvider(ex);
        }
        catch (Exception ex) when (IsTransport(ex))
        {
            throw ToProvider(ex);
        }

        var link = await _links.FirstOrDefaultAsync(new SpinwheelUserLinkByUserNameSpec(eShopUserName), ct);
        if (link == null)
        {
            await _links.AddAsync(new SpinwheelUserLink(eShopUserName, spinwheelUserId), ct);
        }
        else if (link.SpinwheelUserId != spinwheelUserId)
        {
            // Re-linking to a different Spinwheel user cancels any refresh tracked for the old one.
            link.SetSpinwheelUserId(spinwheelUserId);
            link.ClearActiveRefreshRequestId();
            await _links.UpdateAsync(link, ct);
        }

        _logger.LogInformation("Linked eShop user to a Spinwheel user.");
    }

    // ---------------------------------------------------------------- Debts (feature 1)

    public async Task<DebtsResponse> GetDebtsAsync(string eShopUserName, CancellationToken ct)
    {
        var link = await RequireLinkAsync(eShopUserName, ct);
        var profile = await GetUserProfileAsync(link.SpinwheelUserId, ct);
        return ToDebtsResponse(profile);
    }

    // ---------------------------------------------------------------- Save details (feature 2)

    public async Task SaveDetailsAsync(string eShopUserName, string debtId, DebtDetailsInput details, CancellationToken ct)
    {
        var link = await RequireLinkAsync(eShopUserName, ct);
        var profile = await GetUserProfileAsync(link.SpinwheelUserId, ct);

        var debt = FindDebt(profile, debtId);
        if (debt == null)
            throw new DebtManagerException(404, $"No debt with id '{debtId}' was found for this user.");

        var outcome = await TrySaveDetailsAsync(link.SpinwheelUserId, debt.Type, debt.Id, details, ct);
        if (!outcome.Saved)
            throw new DebtManagerException(outcome.Status, outcome.Reason ?? "The details could not be saved.");

        _logger.LogInformation("Saved account details for a {DebtType} debt.", DebtMapping.TypeName(debt.Type));
    }

    // ---------------------------------------------------------------- Make payable (feature 3)

    public async Task<MakeDebtsPayableResponse> MakePayableAsync(
        string eShopUserName, IReadOnlyList<PayableDebtInput> debts, CancellationToken ct)
    {
        var link = await RequireLinkAsync(eShopUserName, ct);

        if (debts == null || debts.Count == 0)
            throw new DebtManagerException(400, "At least one debt must be supplied.");

        foreach (var d in debts)
        {
            if (string.IsNullOrWhiteSpace(d.DebtId))
                throw new DebtManagerException(400, "Every debt must carry a debtId.");
        }

        var profile = await GetUserProfileAsync(link.SpinwheelUserId, ct);
        var byId = FindDebt(profile);

        // Save each debt's details independently; one failure must not stop the others.
        var saveResults = new List<(string DebtId, bool Saved, string? Reason)>();
        foreach (var input in debts)
        {
            var debtId = input.DebtId!.Trim();
            if (!byId.TryGetValue(debtId, out var debt))
            {
                saveResults.Add((debtId, false, $"No debt with id '{debtId}' was found for this user."));
                continue;
            }

            var outcome = await TrySaveDetailsAsync(link.SpinwheelUserId, debt.Type, debt.Id, input, ct);
            saveResults.Add((debtId, outcome.Saved, outcome.Saved ? null : outcome.Reason));
        }

        // Re-read the profile so canBePaid reflects the details just saved.
        var refreshed = await GetUserProfileAsync(link.SpinwheelUserId, ct);
        var payableById = FindDebt(refreshed);

        var response = new MakeDebtsPayableResponse();
        foreach (var r in saveResults)
        {
            payableById.TryGetValue(r.DebtId, out var debt);
            response.Debts.Add(new PayableDebtResult
            {
                DebtId = r.DebtId,
                Saved = r.Saved,
                Reason = r.Reason,
                CanBePaid = debt?.Dto.CanBePaid ?? false
            });
        }

        return response;
    }

    // ---------------------------------------------------------------- Refresh (feature 4)

    public async Task<DebtsResponse> RefreshBalancesAsync(string eShopUserName, CancellationToken ct)
    {
        var link = await RequireLinkAsync(eShopUserName, ct);
        var userId = link.SpinwheelUserId;

        // Find-or-start the refresh under the per-user lock (single-flight), keyed by the eShop user — the key
        // of the link row. The long poll runs outside the lock, so a concurrent request for the same user
        // shares this running refresh rather than starting one.
        var extRequestId = await _refreshLocks.RunExclusiveAsync(eShopUserName, async () =>
        {
            var current = await _links.FirstOrDefaultAsync(new SpinwheelUserLinkByUserNameSpec(eShopUserName), ct);
            var active = current?.ActiveRefreshRequestId;

            if (!string.IsNullOrEmpty(active))
            {
                if (await RefreshExistsAsync(userId, active!, ct))
                    return active!; // resume the refresh already in progress

                // The stored refresh is gone at Spinwheel; drop it and start fresh.
                current!.ClearActiveRefreshRequestId();
                await _links.UpdateAsync(current, ct);
            }

            var profile = await GetUserProfileAsync(userId, ct);
            var refreshCards = EligibleRefreshCards(profile);
            if (refreshCards.Count == 0)
                throw new DebtManagerException(409, "There is nothing to refresh: none of your debts supports a balance refresh.");

            var newExtRequestId = Guid.NewGuid().ToString("N");
            await StartRefreshAsync(userId, newExtRequestId, refreshCards, ct);

            current ??= await _links.FirstOrDefaultAsync(new SpinwheelUserLinkByUserNameSpec(eShopUserName), ct);
            current!.SetActiveRefreshRequestId(newExtRequestId);
            await _links.UpdateAsync(current, ct);

            _logger.LogInformation("Started a balance refresh for {CardCount} debt(s).", refreshCards.Count);
            return newExtRequestId;
        }, ct);

        // Poll until the data is ready or the budget elapses.
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var ready = await RefreshReadyAsync(userId, extRequestId, ct);
            if (ready)
            {
                await ClearRefreshIfMatchesAsync(eShopUserName, extRequestId, ct);
                var profile = await GetUserProfileAsync(userId, ct);
                return ToDebtsResponse(profile);
            }

            if (stopwatch.Elapsed >= RefreshReadyBudget)
                throw new DebtManagerException(409, "The refresh is still running; try again shortly.");

            await Task.Delay(RefreshPollInterval, ct);
        }
    }

    // ---------------------------------------------------------------- Refresh helpers

    private IReadOnlyList<RefreshCreditCards> EligibleRefreshCards(UserProfile profile)
    {
        var cards = new List<RefreshCreditCards>();
        if (profile.CreditCards == null)
            return cards;

        foreach (var card in profile.CreditCards)
        {
            var realtime = card.Capabilities?.Data?.RealtimeBalance;
            if (realtime != null && realtime.Availability == Availability.Supported)
            {
                cards.Add(new RefreshCreditCards
                {
                    Id = card.CreditCardId,
                    Capabilities = new[] { CapabilityRefreshCreditCards.RealtimeBalance }
                });
            }
        }

        return cards;
    }

    private async Task StartRefreshAsync(string userId, string extRequestId, IReadOnlyList<RefreshCreditCards> cards, CancellationToken ct)
    {
        try
        {
            await _client.RealTimeData.RequestLiabilityRefresh(new RequestLiabilityRefreshRequest
            {
                UserId = userId,
                Body = new RefreshLiabilitiesRequest
                {
                    ExtRequestId = extRequestId,
                    CreditCards = cards
                }
            }, cancellationToken: ct);
        }
        catch (ApiException<RequestLiabilityRefreshError> ex)
        {
            if (ex.Error.TryGetLiabilitiesErrorResponse(out var le))
                throw new DebtManagerException(400, FirstMessage(le.Status) ?? "The refresh request was rejected.");
            if (ex.Error.TryGetNotFoundResponse(out var nf))
                throw new DebtManagerException(404, ReasonOr("The user was not found.", nf.Status.Desc, nf.Status.AdditionalProperties));
            throw ToProvider(ex);
        }
        catch (Exception ex) when (IsTransport(ex))
        {
            throw ToProvider(ex);
        }
    }

    /// <summary>True when the refresh exists at Spinwheel; false when Spinwheel reports it does not (404).</summary>
    private async Task<bool> RefreshExistsAsync(string userId, string extRequestId, CancellationToken ct)
    {
        try
        {
            await _client.RealTimeData.GetRefreshStatus(
                new GetRefreshStatusRequest { UserId = userId, ExtRequestId = extRequestId }, cancellationToken: ct);
            return true;
        }
        catch (ApiException<GetRefreshStatusError> ex)
        {
            if (ex.Error.TryGetNotFoundResponse(out _))
                return false;
            throw ToProvider(ex);
        }
        catch (Exception ex) when (IsTransport(ex))
        {
            throw ToProvider(ex);
        }
    }

    /// <summary>True when every refresh transaction has reached a terminal state (completed or failed).</summary>
    private async Task<bool> RefreshReadyAsync(string userId, string extRequestId, CancellationToken ct)
    {
        try
        {
            var response = await _client.RealTimeData.GetRefreshStatus(
                new GetRefreshStatusRequest { UserId = userId, ExtRequestId = extRequestId }, cancellationToken: ct);

            return response.Data.All(t =>
                t.RefreshTransactionStatus == RefreshTransactionStatus.Completed ||
                t.RefreshTransactionStatus == RefreshTransactionStatus.Failed);
        }
        catch (ApiException<GetRefreshStatusError> ex)
        {
            if (ex.Error.TryGetNotFoundResponse(out var nf))
                throw new DebtManagerException(404, ReasonOr("The refresh could not be found.", nf.Status.Desc, nf.Status.AdditionalProperties));
            throw ToProvider(ex);
        }
        catch (Exception ex) when (IsTransport(ex))
        {
            throw ToProvider(ex);
        }
    }

    private async Task ClearRefreshIfMatchesAsync(string eShopUserName, string extRequestId, CancellationToken ct)
    {
        await _refreshLocks.RunExclusiveAsync<object?>(eShopUserName, async () =>
        {
            var current = await _links.FirstOrDefaultAsync(new SpinwheelUserLinkByUserNameSpec(eShopUserName), ct);
            if (current != null && current.ActiveRefreshRequestId == extRequestId)
            {
                current.ClearActiveRefreshRequestId();
                await _links.UpdateAsync(current, ct);
            }
            return null;
        }, ct);
    }

    // ---------------------------------------------------------------- Save-details routing

    private readonly record struct DetailSaveOutcome(bool Saved, int Status, string? Reason)
    {
        public static DetailSaveOutcome Ok() => new(true, 200, null);
        public static DetailSaveOutcome Fail(int status, string reason) => new(false, status, reason);
    }

    private async Task<DetailSaveOutcome> TrySaveDetailsAsync(
        string userId, DebtType type, string id, DebtDetailsInput details, CancellationToken ct)
    {
        var unsupported = CheckSupportedFields(type, details);
        if (unsupported != null)
            return DetailSaveOutcome.Fail(400, unsupported);

        try
        {
            return type switch
            {
                DebtType.CreditCard => await SaveCreditCardAsync(userId, id, details, ct),
                DebtType.StudentLoan => await SaveStudentLoanAsync(userId, id, details, ct),
                DebtType.AutoLoan => await SaveAutoLoanAsync(userId, id, details, ct),
                DebtType.HomeLoan => await SaveHomeLoanAsync(userId, id, details, ct),
                DebtType.PersonalLoan => await SavePersonalLoanAsync(userId, id, details, ct),
                _ => await SaveMiscellaneousAsync(userId, id, details, ct)
            };
        }
        catch (DebtManagerException ex)
        {
            // A format/validation failure raised while building the body.
            return DetailSaveOutcome.Fail(ex.StatusCode, ex.Message);
        }
        catch (Exception ex) when (IsTransport(ex))
        {
            _logger.LogWarning(ex, "Transport failure saving details for a {DebtType} debt.", DebtMapping.TypeName(type));
            return DetailSaveOutcome.Fail(502, "The debt provider is currently unavailable.");
        }
    }

    private static string? CheckSupportedFields(DebtType type, DebtDetailsInput d)
    {
        var hasAccount = !string.IsNullOrWhiteSpace(d.AccountNumber);
        var hasBilling = d.BillingAddress != null;
        var hasExpiry = !string.IsNullOrWhiteSpace(d.CardExpiry);

        if (!hasAccount && !hasBilling && !hasExpiry)
            return "No account details were supplied.";

        switch (type)
        {
            case DebtType.CreditCard:
                if (hasBilling)
                    return "A credit card cannot store a billing address; supply accountNumber or cardExpiry.";
                break;
            case DebtType.StudentLoan:
                if (hasExpiry)
                    return "A student loan cannot store a card expiry; supply accountNumber or billingAddress.";
                break;
            default: // auto / home / personal / other — account number only
                if (hasBilling)
                    return "This debt cannot store a billing address; supply accountNumber.";
                if (hasExpiry)
                    return "This debt cannot store a card expiry; supply accountNumber.";
                break;
        }

        return null;
    }

    private async Task<DetailSaveOutcome> SaveCreditCardAsync(string userId, string id, DebtDetailsInput d, CancellationToken ct)
    {
        var profile = new UpdateCreditCardProfile();
        if (!string.IsNullOrWhiteSpace(d.AccountNumber))
            profile = profile with { AccountNumber = d.AccountNumber!.Trim() };
        if (!string.IsNullOrWhiteSpace(d.CardExpiry))
            profile = profile with { ExpirationDate = BuildExpiry(d.CardExpiry!) };

        try
        {
            await _client.UserManagement.UpdateCreditCard(new UpdateCreditCardOperationRequest
            {
                UserId = userId,
                CreditCardId = id,
                Body = new UpdateCreditCardRequest { CardProfile = profile }
            }, cancellationToken: ct);
            return DetailSaveOutcome.Ok();
        }
        catch (ApiException<UpdateCreditCardError> ex)
        {
            return TranslateUpdateError(
                ex.StatusCode,
                ex.Error.TryGetNotFoundResponse(out var nf) ? nf : null,
                ex.Error.TryGetBadRequestResponse(out var br) ? br : null);
        }
    }

    private async Task<DetailSaveOutcome> SaveStudentLoanAsync(string userId, string id, DebtDetailsInput d, CancellationToken ct)
    {
        var body = new UpdateStudentLoanRequest();
        if (!string.IsNullOrWhiteSpace(d.AccountNumber))
            body = body with { AccountNumber = d.AccountNumber!.Trim() };
        if (d.BillingAddress != null)
            body = body with { Creditor = new CreditorBillingAddress { BillingAddress = BuildAddress(d.BillingAddress) } };

        try
        {
            await _client.UserManagement.UpdateStudentLoan(new UpdateStudentLoanOperationRequest
            {
                UserId = userId,
                StudentLoanId = id,
                Body = body
            }, cancellationToken: ct);
            return DetailSaveOutcome.Ok();
        }
        catch (ApiException<UpdateStudentLoanError> ex)
        {
            return TranslateUpdateError(
                ex.StatusCode,
                ex.Error.TryGetNotFoundResponse(out var nf) ? nf : null,
                ex.Error.TryGetBadRequestResponse(out var br) ? br : null);
        }
    }

    private async Task<DetailSaveOutcome> SaveAutoLoanAsync(string userId, string id, DebtDetailsInput d, CancellationToken ct)
    {
        try
        {
            await _client.UserManagement.UpdateAutoLoan(new UpdateAutoLoanRequest
            {
                UserId = userId,
                AutoLoanId = id,
                Body = BuildLiabilityBody(d)
            }, cancellationToken: ct);
            return DetailSaveOutcome.Ok();
        }
        catch (ApiException<UpdateAutoLoanError> ex)
        {
            return TranslateUpdateError(
                ex.StatusCode,
                ex.Error.TryGetNotFoundResponse(out var nf) ? nf : null,
                ex.Error.TryGetBadRequestResponse(out var br) ? br : null);
        }
    }

    private async Task<DetailSaveOutcome> SaveHomeLoanAsync(string userId, string id, DebtDetailsInput d, CancellationToken ct)
    {
        try
        {
            await _client.UserManagement.UpdateHomeLoan(new UpdateHomeLoanRequest
            {
                UserId = userId,
                HomeLoanId = id,
                Body = BuildLiabilityBody(d)
            }, cancellationToken: ct);
            return DetailSaveOutcome.Ok();
        }
        catch (ApiException<UpdateHomeLoanError> ex)
        {
            return TranslateUpdateError(
                ex.StatusCode,
                ex.Error.TryGetNotFoundResponse(out var nf) ? nf : null,
                ex.Error.TryGetBadRequestResponse(out var br) ? br : null);
        }
    }

    private async Task<DetailSaveOutcome> SavePersonalLoanAsync(string userId, string id, DebtDetailsInput d, CancellationToken ct)
    {
        try
        {
            await _client.UserManagement.UpdatePersonalLoan(new UpdatePersonalLoanRequest
            {
                UserId = userId,
                PersonalLoanId = id,
                Body = BuildLiabilityBody(d)
            }, cancellationToken: ct);
            return DetailSaveOutcome.Ok();
        }
        catch (ApiException<UpdatePersonalLoanError> ex)
        {
            return TranslateUpdateError(
                ex.StatusCode,
                ex.Error.TryGetNotFoundResponse(out var nf) ? nf : null,
                ex.Error.TryGetBadRequestResponse(out var br) ? br : null);
        }
    }

    private async Task<DetailSaveOutcome> SaveMiscellaneousAsync(string userId, string id, DebtDetailsInput d, CancellationToken ct)
    {
        try
        {
            await _client.UserManagement.UpdateMiscellaneousLiability(new UpdateMiscellaneousLiabilityRequest
            {
                UserId = userId,
                MiscellaneousLiabilityId = id,
                Body = BuildLiabilityBody(d)
            }, cancellationToken: ct);
            return DetailSaveOutcome.Ok();
        }
        catch (ApiException<UpdateMiscellaneousLiabilityError> ex)
        {
            return TranslateUpdateError(
                ex.StatusCode,
                ex.Error.TryGetNotFoundResponse(out var nf) ? nf : null,
                ex.Error.TryGetBadRequestResponse(out var br) ? br : null);
        }
    }

    private static UpdateLiabilityRequest BuildLiabilityBody(DebtDetailsInput d)
    {
        // These types accept only an account number, which is required.
        var accountNumber = d.AccountNumber?.Trim();
        if (string.IsNullOrWhiteSpace(accountNumber))
            throw new DebtManagerException(400, "An accountNumber is required for this debt.");

        return new UpdateLiabilityRequest
        {
            LiabilityProfile = new LiabilityProfileRequest { AccountNumber = accountNumber }
        };
    }

    private static UpdateCreditCardExpirationDate BuildExpiry(string cardExpiry)
    {
        var match = ExpiryPattern.Match(cardExpiry.Trim());
        if (!match.Success)
            throw new DebtManagerException(400, "cardExpiry must be in MM/YYYY form.");

        return new UpdateCreditCardExpirationDate
        {
            Month = match.Groups[1].Value,
            Year = match.Groups[2].Value
        };
    }

    private static Address BuildAddress(BillingAddressDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Line1) || string.IsNullOrWhiteSpace(dto.City)
            || string.IsNullOrWhiteSpace(dto.State) || string.IsNullOrWhiteSpace(dto.Zip))
            throw new DebtManagerException(400, "A billing address needs line1, city, state and zip.");

        if (!ZipPattern.IsMatch(dto.Zip!.Trim()))
            throw new DebtManagerException(400, "A billing address zip must be 5 digits.");

        if (!State.TryGetKnownValue(dto.State!.Trim().ToUpperInvariant(), out var state) || state == null)
            throw new DebtManagerException(400, $"'{dto.State}' is not a valid US state code.");

        return new Address
        {
            AddressLine1 = dto.Line1!.Trim(),
            AddressLine2 = string.IsNullOrWhiteSpace(dto.Line2) ? null : dto.Line2!.Trim(),
            City = dto.City!.Trim(),
            State = state,
            Zip = dto.Zip!.Trim()
        };
    }

    private static DetailSaveOutcome TranslateUpdateError(HttpStatusCode status, NotFoundResponse? notFound, BadRequestResponse? badRequest)
    {
        if (notFound != null)
            return DetailSaveOutcome.Fail(404, ReasonOr("The debt was not found.", notFound.Status.Desc, notFound.Status.AdditionalProperties));
        if (badRequest != null)
            return DetailSaveOutcome.Fail(400, ReasonOr("The details were rejected.", badRequest.Status.Desc, badRequest.Status.AdditionalProperties));

        // 401 (our credentials), 403 (our access), 500, or an undeclared status: the caller did nothing wrong.
        return DetailSaveOutcome.Fail(502, "The debt provider could not save the details.");
    }

    /// <summary>
    /// The most specific caller-safe reason from a Spinwheel error status: the first <c>messages[].desc</c>
    /// (which carries the precise cause, e.g. "User not found"), falling back to the status <c>desc</c>, then
    /// to a default. The <c>messages</c> array is not a typed field on these error models, so it is read from
    /// the extension-data bag.
    /// </summary>
    private static string ReasonOr(string fallback, string? desc, SpinwheelApi.Core.Models.AdditionalProperties bag)
    {
        if (bag.TryGetElement("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
        {
            foreach (var message in messages.EnumerateArray())
            {
                if (message.ValueKind == JsonValueKind.Object
                    && message.TryGetProperty("desc", out var d)
                    && d.ValueKind == JsonValueKind.String)
                {
                    var text = d.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                        return text!;
                }
            }
        }

        return string.IsNullOrWhiteSpace(desc) ? fallback : desc!;
    }

    // ---------------------------------------------------------------- Shared helpers

    private async Task<SpinwheelUserLink> RequireLinkAsync(string eShopUserName, CancellationToken ct)
    {
        var link = await _links.FirstOrDefaultAsync(new SpinwheelUserLinkByUserNameSpec(eShopUserName), ct);
        if (link == null)
            throw new DebtManagerException(400, "Link your Spinwheel account first with PUT /api/debts/link.");
        return link;
    }

    private async Task<UserProfile> GetUserProfileAsync(string userId, CancellationToken ct)
    {
        try
        {
            var response = await _client.UserManagement.GetUser(new GetUserRequest { UserId = userId }, cancellationToken: ct);
            return response.Data;
        }
        catch (ApiException<GetUserError> ex)
        {
            if (ex.Error.TryGetNotFoundResponse(out var nf))
                throw new DebtManagerException(404, ReasonOr("The linked Spinwheel user no longer exists.", nf.Status.Desc, nf.Status.AdditionalProperties));
            throw ToProvider(ex);
        }
        catch (Exception ex) when (IsTransport(ex))
        {
            throw ToProvider(ex);
        }
    }

    private static DebtsResponse ToDebtsResponse(UserProfile profile)
    {
        var response = new DebtsResponse();
        foreach (var debt in DebtMapping.MapDebts(profile))
            response.Debts.Add(debt.Dto);
        return response;
    }

    private static ResolvedDebt? FindDebt(UserProfile profile, string debtId)
    {
        var id = debtId?.Trim();
        return DebtMapping.MapDebts(profile).FirstOrDefault(d => d.Id == id);
    }

    private static Dictionary<string, ResolvedDebt> FindDebt(UserProfile profile)
    {
        var map = new Dictionary<string, ResolvedDebt>();
        foreach (var debt in DebtMapping.MapDebts(profile))
            map[debt.Id] = debt;
        return map;
    }

    private static string? FirstMessage(ResponseStatus status)
    {
        if (!string.IsNullOrWhiteSpace(status.Desc))
            return status.Desc;
        var message = status.Messages?.FirstOrDefault();
        return message?.Desc;
    }

    private static bool IsTransport(Exception ex) =>
        ex is SdkConnectionException or ResponseDeserializationException or AuthSchemeException;

    private DebtManagerException ToProvider(Exception ex)
    {
        _logger.LogWarning(ex, "Spinwheel call failed: {ExceptionType}.", ex.GetType().Name);
        return new DebtManagerException(502, "The debt provider is currently unavailable.", ex);
    }
}
