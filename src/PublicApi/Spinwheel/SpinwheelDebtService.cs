using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SpinwheelApi;
using SpinwheelApi.Core.Exceptions;
using SpinwheelApi.Errors;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;
using SpinwheelApi.Requests.RealTimeData;
using SpinwheelApi.Requests.UserManagement;

using static Microsoft.eShopWeb.PublicApi.Spinwheel.SpinwheelErrorTranslator;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Implements the debt manager over the Spinwheel SDK. See <see cref="ISpinwheelDebtService"/>.
/// </summary>
public sealed class SpinwheelDebtService : ISpinwheelDebtService
{
    private static readonly TimeSpan RefreshBudget = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly SpinwheelApiClient _client;
    private readonly DebtLinkStore _store;
    private readonly ILogger<SpinwheelDebtService> _logger;
    private readonly TimeProvider _clock;

    public SpinwheelDebtService(
        SpinwheelApiClient client,
        DebtLinkStore store,
        ILogger<SpinwheelDebtService> logger,
        TimeProvider clock)
    {
        _client = client;
        _store = store;
        _logger = logger;
        _clock = clock;
    }

    public void LinkUser(string callerId, string spinwheelUserId)
    {
        _store.Link(callerId, spinwheelUserId);
        _logger.LogInformation("Shopper linked to a Spinwheel user.");
    }

    public async Task<IReadOnlyList<DebtView>> GetDebtsAsync(string callerId, CancellationToken ct)
    {
        var userId = ResolveUserId(callerId);
        var profile = await GetProfileAsync(userId, ct);
        return ProjectDebts(profile);
    }

    public async Task SaveDetailsAsync(string callerId, string debtId, DebtDetailsInput details, CancellationToken ct)
    {
        var userId = ResolveUserId(callerId);
        var profile = await GetProfileAsync(userId, ct);
        var index = BuildTypeIndex(profile);

        if (!index.TryGetValue(debtId, out var type))
        {
            throw new SpinwheelException(404, $"Spinwheel does not know a debt with id '{debtId}' for this user.");
        }

        await SaveOneAsync(userId, debtId, type, details, ct);
    }

    public async Task<IReadOnlyList<PayableResultItem>> MakePayableAsync(
        string callerId,
        IReadOnlyList<(string DebtId, DebtDetailsInput Details)> debts,
        CancellationToken ct)
    {
        var userId = ResolveUserId(callerId);
        var profile = await GetProfileAsync(userId, ct);
        var index = BuildTypeIndex(profile);

        // Save each debt's details independently; one failure must not stop the others.
        var saved = new List<(string DebtId, bool Saved, string? Reason)>(debts.Count);
        foreach (var (debtId, details) in debts)
        {
            if (!index.TryGetValue(debtId, out var type))
            {
                saved.Add((debtId, false, $"Spinwheel does not know a debt with id '{debtId}' for this user."));
                continue;
            }

            try
            {
                await SaveOneAsync(userId, debtId, type, details, ct);
                saved.Add((debtId, true, null));
            }
            catch (SpinwheelException ex)
            {
                _logger.LogWarning(ex, "Saving details for a debt failed during make-payable.");
                saved.Add((debtId, false, ex.Reason));
            }
        }

        // Re-read once to learn which debts can now be paid.
        var after = await GetProfileAsync(userId, ct);
        var payable = ProjectDebts(after).ToDictionary(d => d.DebtId, d => d.CanBePaid, StringComparer.Ordinal);

        return saved
            .Select(s => new PayableResultItem
            {
                DebtId = s.DebtId,
                Saved = s.Saved,
                Reason = s.Reason,
                CanBePaid = payable.TryGetValue(s.DebtId, out var can) && can,
            })
            .ToList();
    }

    public async Task<IReadOnlyList<DebtView>> RefreshBalancesAsync(string callerId, CancellationToken ct)
    {
        var userId = ResolveUserId(callerId);
        var profile = await GetProfileAsync(userId, ct);
        var cardIds = RefreshableCardIds(profile);

        if (cardIds.Count == 0)
        {
            throw new SpinwheelException(409, "None of your debts supports a balance refresh. There is nothing to refresh.");
        }

        var deadline = _clock.GetUtcNow() + RefreshBudget;
        var extRequestId = await StartOrAdoptRefreshAsync(userId, cardIds, ct);

        // Poll outside the per-user turnstile; the extRequestId is the shared key.
        while (true)
        {
            var transactions = await GetRefreshStatusAsync(userId, extRequestId, ct);
            if (transactions is null || AllTerminal(transactions))
            {
                _store.ClearInFlightRefresh(userId);
                break;
            }

            if (_clock.GetUtcNow() >= deadline)
            {
                // Keep the in-flight extRequestId so the shopper's next request picks up this same
                // refresh rather than starting another.
                throw new SpinwheelException(409, "Your balance refresh is still running. Please try again shortly.");
            }

            await Task.Delay(PollInterval, _clock, ct);
        }

        var refreshed = await GetProfileAsync(userId, ct);
        return ProjectDebts(refreshed);
    }

    // ------------------------------------------------------------------ refresh coordination

    /// <summary>
    /// Under the per-user turnstile: adopt the user's genuinely in-flight refresh if there is one,
    /// otherwise start a new one with a fresh unique extRequestId. Converges on the extRequestId so a
    /// repeat, a race, or a dropped start never produces a second refresh.
    /// </summary>
    private async Task<string> StartOrAdoptRefreshAsync(string userId, IReadOnlyList<string> cardIds, CancellationToken ct)
    {
        var turn = _store.GetRefreshTurn(userId);
        await turn.WaitAsync(ct);
        try
        {
            if (_store.TryGetInFlightRefresh(userId, out var existing))
            {
                var status = await GetRefreshStatusAsync(userId, existing, ct);
                if (status is not null && !AllTerminal(status))
                {
                    return existing; // a real, still-running refresh — pick it up
                }

                // Stale or already finished — discard and start a fresh one.
                _store.ClearInFlightRefresh(userId);
            }

            var extRequestId = Guid.NewGuid().ToString("N");
            // Store the key BEFORE the write so a dropped start is reconciled, not duplicated.
            _store.SetInFlightRefresh(userId, extRequestId);
            try
            {
                // A client disconnect must not cut a write the provider may already be running; the
                // stored extRequestId reconciles it. Bound only by the SDK's per-attempt timeout.
                await StartRefreshAsync(userId, extRequestId, cardIds, CancellationToken.None);
            }
            catch (SpinwheelException)
            {
                // Unknown outcome: the refresh may have started before the failure. Find by the key.
                if (await GetRefreshStatusAsync(userId, extRequestId, ct) is not null)
                {
                    return extRequestId; // it landed — keep it in flight
                }

                _store.ClearInFlightRefresh(userId);
                throw;
            }

            return extRequestId;
        }
        finally
        {
            turn.Release();
        }
    }

    private static bool AllTerminal(IReadOnlyList<RefreshLiabilitiesTransaction> transactions) =>
        transactions.All(t =>
            t.RefreshTransactionStatus == RefreshTransactionStatus.Completed
            || t.RefreshTransactionStatus == RefreshTransactionStatus.Failed);

    // ------------------------------------------------------------------ SDK calls (mapped)

    private async Task<UserProfile> GetProfileAsync(string userId, CancellationToken ct)
    {
        try
        {
            var response = await _client.UserManagement.GetUser(
                new GetUserRequest { UserId = userId }, cancellationToken: ct);
            return response.Data;
        }
        catch (ApiException<GetUserError> ex)
        {
            throw MapProvider(ex.StatusCode, ex.Error.Match(
                onBadRequestResponse: Desc,
                onInternalServerErrorResponse: Desc,
                onNotFoundResponse: Desc,
                onUnauthorizedResponse: Desc,
                otherwise: Raw), ex);
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    private async Task StartRefreshAsync(string userId, string extRequestId, IReadOnlyList<string> cardIds, CancellationToken ct)
    {
        try
        {
            await _client.RealTimeData.RequestLiabilityRefresh(new RequestLiabilityRefreshRequest
            {
                UserId = userId,
                Body = new RefreshLiabilitiesRequest
                {
                    ExtRequestId = extRequestId,
                    CreditCards = cardIds
                        .Select(id => new RefreshCreditCards
                        {
                            Id = id,
                            Capabilities = new[] { CapabilityRefreshCreditCards.RealtimeBalance },
                        })
                        .ToList(),
                },
            }, cancellationToken: ct);
        }
        catch (ApiException<RequestLiabilityRefreshError> ex)
        {
            throw MapProvider(ex.StatusCode, ex.Error.Match(
                onInternalServerErrorResponse: Desc,
                onLiabilitiesErrorResponse: Desc,
                onNotFoundResponse: Desc,
                onUnauthorizedResponse: Desc,
                otherwise: Raw), ex);
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    /// <summary>Poll one refresh. Returns its transactions, or null when Spinwheel has no such refresh (404).</summary>
    private async Task<IReadOnlyList<RefreshLiabilitiesTransaction>?> GetRefreshStatusAsync(
        string userId, string extRequestId, CancellationToken ct)
    {
        try
        {
            var response = await _client.RealTimeData.GetRefreshStatus(
                new GetRefreshStatusRequest { UserId = userId, ExtRequestId = extRequestId },
                cancellationToken: ct);
            return response.Data;
        }
        catch (ApiException<GetRefreshStatusError> ex) when (ex.Error.TryGetNotFoundResponse(out _))
        {
            return null;
        }
        catch (ApiException<GetRefreshStatusError> ex)
        {
            throw MapProvider(ex.StatusCode, ex.Error.Match(
                onBadRequestResponse: Desc,
                onInternalServerErrorResponse: Desc,
                onNotFoundResponse: Desc,
                onUnauthorizedResponse: Desc,
                otherwise: Raw), ex);
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    // ------------------------------------------------------------------ writes by debt type

    private async Task SaveOneAsync(string userId, string debtId, string type, DebtDetailsInput details, CancellationToken ct)
    {
        if (details.IsEmpty)
        {
            throw new SpinwheelException(400, "Provide at least one of accountNumber, billingAddress or cardExpiry.");
        }

        switch (type)
        {
            case DebtType.CreditCard:
                await SaveCreditCardAsync(userId, debtId, details, ct);
                break;
            case DebtType.StudentLoan:
                await SaveStudentLoanAsync(userId, debtId, details, ct);
                break;
            default: // autoLoan, homeLoan, personalLoan, other — account number only
                await SaveLiabilityAsync(userId, debtId, type, details, ct);
                break;
        }
    }

    private async Task SaveCreditCardAsync(string userId, string cardId, DebtDetailsInput details, CancellationToken ct)
    {
        if (details.BillingAddress is not null)
        {
            throw new SpinwheelException(400, "A credit card debt cannot store a billing address.");
        }
        if (string.IsNullOrWhiteSpace(details.AccountNumber) && string.IsNullOrWhiteSpace(details.CardExpiry))
        {
            throw new SpinwheelException(400, "A credit card debt needs an accountNumber or a cardExpiry.");
        }

        UpdateCreditCardExpirationDate? expiry = null;
        if (!string.IsNullOrWhiteSpace(details.CardExpiry))
        {
            expiry = ParseExpiry(details.CardExpiry!);
        }

        if (!string.IsNullOrWhiteSpace(details.AccountNumber) && !IsDigits(details.AccountNumber!))
        {
            throw new SpinwheelException(400, "accountNumber must contain digits only.");
        }

        try
        {
            await _client.UserManagement.UpdateCreditCard(new UpdateCreditCardOperationRequest
            {
                UserId = userId,
                CreditCardId = cardId,
                Body = new UpdateCreditCardRequest
                {
                    CardProfile = new UpdateCreditCardProfile
                    {
                        AccountNumber = string.IsNullOrWhiteSpace(details.AccountNumber) ? null : details.AccountNumber,
                        ExpirationDate = expiry,
                    },
                },
            }, cancellationToken: ct);
        }
        catch (ApiException<UpdateCreditCardError> ex)
        {
            throw MapProvider(ex.StatusCode, ex.Error.Match(
                onBadRequestResponse: Desc,
                onInternalServerErrorResponse: Desc,
                onNotFoundResponse: Desc,
                onUnauthorizedResponse: Desc,
                otherwise: Raw), ex);
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    private async Task SaveStudentLoanAsync(string userId, string studentLoanId, DebtDetailsInput details, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(details.CardExpiry))
        {
            throw new SpinwheelException(400, "A student loan debt cannot store a card expiry.");
        }
        if (string.IsNullOrWhiteSpace(details.AccountNumber) && details.BillingAddress is null)
        {
            throw new SpinwheelException(400, "A student loan debt needs an accountNumber or a billingAddress.");
        }

        CreditorBillingAddress? creditor = null;
        if (details.BillingAddress is not null)
        {
            creditor = new CreditorBillingAddress { BillingAddress = BuildAddress(details.BillingAddress) };
        }

        try
        {
            await _client.UserManagement.UpdateStudentLoan(new UpdateStudentLoanOperationRequest
            {
                UserId = userId,
                StudentLoanId = studentLoanId,
                Body = new UpdateStudentLoanRequest
                {
                    AccountNumber = string.IsNullOrWhiteSpace(details.AccountNumber) ? null : details.AccountNumber,
                    Creditor = creditor,
                },
            }, cancellationToken: ct);
        }
        catch (ApiException<UpdateStudentLoanError> ex)
        {
            throw MapProvider(ex.StatusCode, ex.Error.Match(
                onBadRequestResponse: Desc,
                onInternalServerErrorResponse: Desc,
                onNotFoundResponse: Desc,
                onUnauthorizedResponse: Desc,
                otherwise: Raw), ex);
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    private async Task SaveLiabilityAsync(string userId, string debtId, string type, DebtDetailsInput details, CancellationToken ct)
    {
        if (details.BillingAddress is not null)
        {
            throw new SpinwheelException(400, $"A {type} debt cannot store a billing address.");
        }
        if (!string.IsNullOrWhiteSpace(details.CardExpiry))
        {
            throw new SpinwheelException(400, $"A {type} debt cannot store a card expiry.");
        }
        if (string.IsNullOrWhiteSpace(details.AccountNumber))
        {
            throw new SpinwheelException(400, $"A {type} debt needs an accountNumber.");
        }

        var body = new UpdateLiabilityRequest
        {
            LiabilityProfile = new LiabilityProfileRequest { AccountNumber = details.AccountNumber! },
        };

        try
        {
            switch (type)
            {
                case DebtType.AutoLoan:
                    await _client.UserManagement.UpdateAutoLoan(new UpdateAutoLoanRequest
                    { UserId = userId, AutoLoanId = debtId, Body = body }, cancellationToken: ct);
                    break;
                case DebtType.HomeLoan:
                    await _client.UserManagement.UpdateHomeLoan(new UpdateHomeLoanRequest
                    { UserId = userId, HomeLoanId = debtId, Body = body }, cancellationToken: ct);
                    break;
                case DebtType.PersonalLoan:
                    await _client.UserManagement.UpdatePersonalLoan(new UpdatePersonalLoanRequest
                    { UserId = userId, PersonalLoanId = debtId, Body = body }, cancellationToken: ct);
                    break;
                default: // DebtType.Other
                    await _client.UserManagement.UpdateMiscellaneousLiability(new UpdateMiscellaneousLiabilityRequest
                    { UserId = userId, MiscellaneousLiabilityId = debtId, Body = body }, cancellationToken: ct);
                    break;
            }
        }
        catch (ApiException<UpdateAutoLoanError> ex) { throw MapLiabilityError(ex.StatusCode, ex.Error, ex); }
        catch (ApiException<UpdateHomeLoanError> ex) { throw MapLiabilityError(ex.StatusCode, ex.Error, ex); }
        catch (ApiException<UpdatePersonalLoanError> ex) { throw MapLiabilityError(ex.StatusCode, ex.Error, ex); }
        catch (ApiException<UpdateMiscellaneousLiabilityError> ex) { throw MapLiabilityError(ex.StatusCode, ex.Error, ex); }
        catch (SdkException ex) { throw Translate(ex); }
    }

    private static SpinwheelException MapLiabilityError(System.Net.HttpStatusCode status, UpdateAutoLoanError e, Exception inner) =>
        MapProvider(status, e.Match(Desc, Desc, Desc, Desc, Raw), inner);

    private static SpinwheelException MapLiabilityError(System.Net.HttpStatusCode status, UpdateHomeLoanError e, Exception inner) =>
        MapProvider(status, e.Match(Desc, Desc, Desc, Desc, Raw), inner);

    private static SpinwheelException MapLiabilityError(System.Net.HttpStatusCode status, UpdatePersonalLoanError e, Exception inner) =>
        MapProvider(status, e.Match(Desc, Desc, Desc, Desc, Raw), inner);

    private static SpinwheelException MapLiabilityError(System.Net.HttpStatusCode status, UpdateMiscellaneousLiabilityError e, Exception inner) =>
        MapProvider(status, e.Match(Desc, Desc, Desc, Desc, Raw), inner);

    // ------------------------------------------------------------------ helpers

    private string ResolveUserId(string callerId)
    {
        if (_store.TryGetUserId(callerId, out var userId) && !string.IsNullOrWhiteSpace(userId))
        {
            return userId;
        }

        throw new SpinwheelException(400, "No Spinwheel user is linked. Link one first with PUT /api/debts/link.");
    }

    private static UpdateCreditCardExpirationDate ParseExpiry(string cardExpiry)
    {
        var parts = cardExpiry.Split('/');
        if (parts.Length != 2)
        {
            throw new SpinwheelException(400, "cardExpiry must be in MM/YYYY format.");
        }

        var month = parts[0].Trim();
        var year = parts[1].Trim();

        if (!System.Text.RegularExpressions.Regex.IsMatch(month, "^(0[1-9]|1[0-2])$")
            || !System.Text.RegularExpressions.Regex.IsMatch(year, "^[0-9]{4}$"))
        {
            throw new SpinwheelException(400, "cardExpiry must be in MM/YYYY format with a 2-digit month and 4-digit year.");
        }

        return new UpdateCreditCardExpirationDate { Month = month, Year = year };
    }

    private static Address BuildAddress(BillingAddressInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Line1)
            || string.IsNullOrWhiteSpace(input.City)
            || string.IsNullOrWhiteSpace(input.State)
            || string.IsNullOrWhiteSpace(input.Zip))
        {
            throw new SpinwheelException(400, "billingAddress needs line1, city, state and zip.");
        }

        if (!State.TryGetKnownValue(input.State!.Trim().ToUpperInvariant(), out var state) || state is null)
        {
            throw new SpinwheelException(400, $"'{input.State}' is not a recognised US state.");
        }

        return new Address
        {
            AddressLine1 = input.Line1!,
            AddressLine2 = string.IsNullOrWhiteSpace(input.Line2) ? null : input.Line2,
            City = input.City!,
            State = state,
            Zip = input.Zip!,
        };
    }

    private static bool IsDigits(string s) => s.Length > 0 && s.All(char.IsDigit);

    // ------------------------------------------------------------------ projection

    private List<DebtView> ProjectDebts(UserProfile p)
    {
        var list = new List<DebtView>();

        foreach (var c in p.CreditCards ?? Array.Empty<CreditCardResponse>())
            list.Add(ToView(c.CreditCardId, DebtType.CreditCard, c.BalanceDetails?.OutstandingBalance, c.Capabilities));
        foreach (var s in p.StudentLoans ?? Array.Empty<StudentLoanResponse>())
            list.Add(ToView(s.StudentLoanId, DebtType.StudentLoan, s.BalanceDetails.OutstandingBalance, s.Capabilities));
        foreach (var a in p.AutoLoans ?? Array.Empty<AutoLoanResponse>())
            list.Add(ToView(a.AutoLoanId, DebtType.AutoLoan, a.BalanceDetails.OutstandingBalance, a.Capabilities));
        foreach (var h in p.HomeLoans ?? Array.Empty<HomeLoanResponse>())
            list.Add(ToView(h.HomeLoanId, DebtType.HomeLoan, h.BalanceDetails.OutstandingBalance, h.Capabilities));
        foreach (var pl in p.PersonalLoans ?? Array.Empty<PersonalLoanResponse>())
            list.Add(ToView(pl.PersonalLoanId, DebtType.PersonalLoan, pl.BalanceDetails.OutstandingBalance, pl.Capabilities));
        foreach (var m in p.MiscellaneousLiabilities ?? Array.Empty<MiscellaneousLiabilityResponse>())
            list.Add(ToView(m.MiscellaneousLiabilityId, DebtType.Other, m.BalanceDetails.OutstandingBalance, m.Capabilities));

        return list;
    }

    private DebtView ToView(string id, string type, double? outstanding, CapabilityMatrix? caps)
    {
        var (canBePaid, missing) = Payability(caps);
        return new DebtView
        {
            DebtId = id,
            Type = type,
            Balance = (decimal)(outstanding ?? 0d),
            CanBePaid = canBePaid,
            Missing = missing,
        };
    }

    private static Dictionary<string, string> BuildTypeIndex(UserProfile p)
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in p.CreditCards ?? Array.Empty<CreditCardResponse>()) index[c.CreditCardId] = DebtType.CreditCard;
        foreach (var s in p.StudentLoans ?? Array.Empty<StudentLoanResponse>()) index[s.StudentLoanId] = DebtType.StudentLoan;
        foreach (var a in p.AutoLoans ?? Array.Empty<AutoLoanResponse>()) index[a.AutoLoanId] = DebtType.AutoLoan;
        foreach (var h in p.HomeLoans ?? Array.Empty<HomeLoanResponse>()) index[h.HomeLoanId] = DebtType.HomeLoan;
        foreach (var pl in p.PersonalLoans ?? Array.Empty<PersonalLoanResponse>()) index[pl.PersonalLoanId] = DebtType.PersonalLoan;
        foreach (var m in p.MiscellaneousLiabilities ?? Array.Empty<MiscellaneousLiabilityResponse>()) index[m.MiscellaneousLiabilityId] = DebtType.Other;
        return index;
    }

    private static List<string> RefreshableCardIds(UserProfile p)
    {
        var ids = new List<string>();
        foreach (var c in p.CreditCards ?? Array.Empty<CreditCardResponse>())
        {
            var realtime = c.Capabilities?.Data?.RealtimeBalance;
            if (realtime is not null && realtime.Availability == Availability.Supported)
            {
                ids.Add(c.CreditCardId);
            }
        }
        return ids;
    }

    private (bool CanBePaid, IReadOnlyList<string> Missing) Payability(CapabilityMatrix? caps)
    {
        var billPayment = caps?.Payments?.BillPayment;
        if (billPayment is null)
        {
            return (false, Array.Empty<string>());
        }

        if (billPayment.Availability == Availability.Supported)
        {
            return (true, Array.Empty<string>());
        }

        if (billPayment.Availability == Availability.FieldError)
        {
            var missing = new List<string>();
            foreach (var fieldError in billPayment.FieldErrors ?? Array.Empty<FieldError>())
            {
                var name = MapFieldToDetailName(fieldError.Field);
                if (!missing.Contains(name))
                {
                    missing.Add(name);
                }
            }

            if (missing.Count == 0)
            {
                _logger.LogWarning("A bill-payment capability reported FIELD_ERROR with no field codes.");
            }

            return (false, missing);
        }

        return (false, Array.Empty<string>());
    }

    /// <summary>
    /// Map a Spinwheel billPayment field-error code to the detail name features use. The code set is
    /// not enumerated in the SDK, so this maps by shape and surfaces any unrecognised code verbatim
    /// (never dropped), logging it once so the map can be extended.
    /// </summary>
    private string MapFieldToDetailName(string field)
    {
        var f = field.ToUpperInvariant();

        if (f.Contains("EXPIR"))
        {
            return DetailField.CardExpiry;
        }
        if (f.Contains("ADDRESS") || f.Contains("BILLING") || f.Contains("ZIP") || f.Contains("POSTAL")
            || f.Contains("STATE") || f.Contains("CITY"))
        {
            return DetailField.BillingAddress;
        }
        if (f.Contains("ACCOUNT") || f.Contains("NUMBER"))
        {
            return DetailField.AccountNumber;
        }

        _logger.LogWarning("Unrecognised Spinwheel bill-payment field code '{Field}'.", field);
        return field;
    }
}
