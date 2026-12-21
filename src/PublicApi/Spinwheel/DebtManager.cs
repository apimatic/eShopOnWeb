using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.DebtManagerAggregate;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SpinwheelApi;
using SpinwheelApi.Core.Exceptions;
using SpinwheelApi.Errors;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;
using SpinwheelApi.Requests.RealTimeData;
using SpinwheelApi.Requests.UserManagement;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// The debt manager: every Spinwheel call the shopper features make goes through here, bounded in time
/// and translated into <see cref="DebtManagerException"/> (always a 4xx with a reason) on failure.
/// </summary>
public sealed partial class DebtManager
{
    /// <summary>Whole-call budget for one Spinwheel call (all its attempts and backoff).</summary>
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(25);

    /// <summary>How long a refresh may take before the shopper is told it is still running.</summary>
    internal static readonly TimeSpan RefreshWindow = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan RefreshPollInterval = TimeSpan.FromSeconds(2);

    /// <summary>When Spinwheel gives no next-eligible time, a finished refresh counts as current this long.</summary>
    private static readonly TimeSpan RefreshCurrentFallback = TimeSpan.FromMinutes(15);

    private const int MaxDebtsPerRequest = 50;

    private readonly SpinwheelApiClient _client;
    private readonly SpinwheelLinkStore _links;
    private readonly KeyedTurns _turns;
    private readonly RefreshFlights _flights;
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _clock;
    private readonly ILogger<DebtManager> _logger;

    public DebtManager(SpinwheelApiClient client, SpinwheelLinkStore links, KeyedTurns turns, RefreshFlights flights,
        IServiceScopeFactory scopes, ILogger<DebtManager> logger, TimeProvider? clock = null)
    {
        _client = client;
        _links = links;
        _turns = turns;
        _flights = flights;
        _scopes = scopes;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    // =====================================================================================
    // Link
    // =====================================================================================

    /// <summary>Links the shopper to an existing Spinwheel user, after Spinwheel confirms it exists.</summary>
    public async Task<string> LinkAsync(string buyerId, string? userId, CancellationToken cancellationToken)
    {
        userId = userId?.Trim();
        if (string.IsNullOrEmpty(userId))
        {
            throw DebtManagerException.BadRequest("userId is required.");
        }
        if (userId.Length > 64 || userId.Any(char.IsWhiteSpace))
        {
            throw DebtManagerException.BadRequest("userId is not a valid Spinwheel user ID.");
        }

        // Spinwheel must know the user under this app's key (404 otherwise).
        var profile = await GetProfileAsync(userId, "find that Spinwheel user", cancellationToken, notFoundReason:
            "Spinwheel has no user with this userId.");

        return await _turns.RunAsync($"link:{buyerId}", async () =>
        {
            var owner = await _links.FindBySpinwheelUserAsync(profile.UserId, CancellationToken.None);
            if (owner is not null && !string.Equals(owner.BuyerId, buyerId, StringComparison.Ordinal))
            {
                throw DebtManagerException.Conflict("This Spinwheel user is already linked to another shopper.");
            }

            var link = await _links.FindByBuyerAsync(buyerId, CancellationToken.None);
            if (link is not null && link.SpinwheelUserId == profile.UserId)
            {
                return link.SpinwheelUserId; // a repeat of the same link: same success
            }

            var isNew = link is null;
            if (link is null)
            {
                link = new SpinwheelLink(buyerId, profile.UserId);
            }
            else
            {
                link.RelinkTo(profile.UserId);
            }

            if (!await _links.TrySaveAsync(link, isNew, CancellationToken.None))
            {
                // Another instance saved first: the stored row decides.
                var stored = await _links.FindByBuyerAsync(buyerId, CancellationToken.None);
                if (stored?.SpinwheelUserId == profile.UserId)
                {
                    return profile.UserId;
                }
                throw DebtManagerException.Conflict("This Spinwheel user is already linked to another shopper.");
            }

            _logger.LogInformation("Linked shopper to Spinwheel user {SpinwheelUserId}", profile.UserId);
            return profile.UserId;
        }, cancellationToken);
    }

    // =====================================================================================
    // Feature 1 — debts
    // =====================================================================================

    public async Task<IReadOnlyList<DebtDto>> ListAsync(string buyerId, CancellationToken cancellationToken)
    {
        var link = await _links.RequireAsync(buyerId, cancellationToken);
        var profile = await GetProfileAsync(link.SpinwheelUserId, "load your debts", cancellationToken);
        return Debts(profile);
    }

    // =====================================================================================
    // Feature 2 — account details
    // =====================================================================================

    /// <summary>Saves one debt's details. 404 when Spinwheel does not know the debt for the linked user.</summary>
    public async Task<DebtDto?> SaveDetailsAsync(string buyerId, string debtId, DebtDetailsDto? details, CancellationToken cancellationToken)
    {
        if (details is null || (details.AccountNumber is null && details.BillingAddress is null && details.CardExpiry is null))
        {
            throw DebtManagerException.BadRequest("Send at least one of accountNumber, billingAddress or cardExpiry.");
        }

        var link = await _links.RequireAsync(buyerId, cancellationToken);
        var profile = await GetProfileAsync(link.SpinwheelUserId, "load your debts", cancellationToken);
        var debt = FindDebt(profile, debtId)
            ?? throw DebtManagerException.NotFound($"Spinwheel does not know a debt with debtId '{debtId}' for your linked user.");

        var update = Validate(debt.Type, details);
        await SaveAsync(link.SpinwheelUserId, debt, update);

        // Show the debt as Spinwheel now sees it. The details are saved whatever this read returns.
        try
        {
            var after = await GetProfileAsync(link.SpinwheelUserId, "reload the debt", cancellationToken);
            var refreshed = FindDebt(after, debt.DebtId);
            return refreshed is null ? null : ToDto(refreshed);
        }
        catch (DebtManagerException ex)
        {
            _logger.LogWarning("Details saved for debt {DebtId} but reloading it failed: {Reason}", debt.DebtId, ex.Reason);
            return null;
        }
    }

    // =====================================================================================
    // Feature 3 — make debts payable
    // =====================================================================================

    public async Task<IReadOnlyList<PayableResult>> MakePayableAsync(string buyerId, IReadOnlyList<PayableDebtInput>? debts, CancellationToken cancellationToken)
    {
        if (debts is null || debts.Count == 0)
        {
            throw DebtManagerException.BadRequest("Send at least one debt.");
        }
        if (debts.Count > MaxDebtsPerRequest)
        {
            throw DebtManagerException.BadRequest($"Send at most {MaxDebtsPerRequest} debts per request.");
        }
        if (debts.Any(d => d is null || string.IsNullOrWhiteSpace(d.DebtId)))
        {
            throw DebtManagerException.BadRequest("Every debt needs a debtId.");
        }
        var duplicate = debts.GroupBy(d => d.DebtId!.Trim(), StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw DebtManagerException.BadRequest($"debtId '{duplicate.Key}' is sent more than once.");
        }

        var link = await _links.RequireAsync(buyerId, cancellationToken);
        var profile = await GetProfileAsync(link.SpinwheelUserId, "load your debts", cancellationToken);

        // Each debt is saved on its own: a refusal for one does not stop the others.
        var outcomes = new (bool Saved, string? Reason)[debts.Count];
        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(debts.Select(async (input, index) =>
        {
            await gate.WaitAsync(CancellationToken.None);
            try
            {
                var debtId = input.DebtId!.Trim();
                var debt = FindDebt(profile, debtId);
                if (debt is null)
                {
                    outcomes[index] = (false, $"Spinwheel does not know a debt with debtId '{debtId}' for your linked user.");
                    return;
                }
                var update = Validate(debt.Type, input);
                await SaveAsync(link.SpinwheelUserId, debt, update);
                outcomes[index] = (true, null);
            }
            catch (DebtManagerException ex)
            {
                outcomes[index] = (false, ex.Reason);
            }
            finally
            {
                gate.Release();
            }
        }));

        // Then ask Spinwheel which debts can now be paid (capabilities are re-read after updates).
        UserProfile after;
        try
        {
            after = await GetProfileAsync(link.SpinwheelUserId, "report which debts can be paid", cancellationToken);
        }
        catch (DebtManagerException ex)
        {
            // Saving again is safe (each save sets the same values), so the shopper can simply resend.
            var saved = outcomes.Count(o => o.Saved);
            throw new DebtManagerException(ex.StatusCode,
                $"{saved} of {debts.Count} debts' details were saved, but {ex.Reason} Send the same request again to get the result.", ex);
        }

        return debts.Select((input, index) =>
        {
            var debtId = input.DebtId!.Trim();
            var current = FindDebt(after, debtId);
            return new PayableResult
            {
                DebtId = debtId,
                Saved = outcomes[index].Saved,
                Reason = outcomes[index].Reason,
                CanBePaid = current is not null && CanBePaid(current.Capabilities),
            };
        }).ToList();
    }

    // =====================================================================================
    // Spinwheel calls
    // =====================================================================================

    private async Task<UserProfile> GetProfileAsync(string userId, string action, CancellationToken cancellationToken, string? notFoundReason = null)
    {
        try
        {
            var response = await Bounded(ct => _client.UserManagement.GetUser(new GetUserRequest { UserId = userId }, cancellationToken: ct),
                cancellationToken);
            return response.Data;
        }
        catch (ApiException<GetUserError> ex)
        {
            if (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw DebtManagerException.NotFound(notFoundReason ?? "Spinwheel no longer knows your linked user.");
            }
            var reason = SpinwheelErrors.Describe(ex.Error);
            LogSpinwheelError("GetUser", ex.StatusCode, reason);
            throw SpinwheelErrors.FromStatus(ex.StatusCode, reason, action, ex);
        }
        catch (SdkException ex)
        {
            LogSdkFailure("GetUser", ex);
            throw SpinwheelErrors.FromSdk(ex, action);
        }
    }

    /// <summary>
    /// Bounds one Spinwheel call. A read also stops when the shopper hangs up; a write
    /// (<paramref name="callerToken"/> = none) runs on the budget alone so a dropped connection never
    /// cuts it after Spinwheel may have acted.
    /// </summary>
    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken callerToken, TimeSpan? budget = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(budget ?? CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
        {
            // Our budget ran out (not the caller's cancellation): report it like a timeout.
            throw new SdkTimeoutException("Spinwheel call exceeded its budget.", ex)
            {
                Method = System.Net.Http.HttpMethod.Get,
                RequestUri = new Uri("about:blank"),
                Timeout = budget ?? CallBudget,
            };
        }
    }

    private void LogSpinwheelError(string operation, HttpStatusCode status, string reason)
    {
        var code = (int)status;
        if (code is 401 or 403)
        {
            _logger.LogError("Spinwheel {Operation} refused this app's credentials: {Status} {Reason}", operation, code, reason);
        }
        else
        {
            _logger.LogWarning("Spinwheel {Operation} failed: {Status} {Reason}", operation, code, reason);
        }
    }

    private void LogSdkFailure(string operation, SdkException ex)
    {
        if (ex is ResponseDeserializationException rde)
        {
            _logger.LogError("Spinwheel {Operation} answered {Status} with a body that does not match {Type}", operation,
                (int)rde.StatusCode, rde.TargetType.Name);
        }
        else
        {
            _logger.LogWarning("Spinwheel {Operation} failed: {Failure}", operation, ex.GetType().Name);
        }
    }

    // =====================================================================================
    // Debt mapping (feature 1)
    // =====================================================================================

    /// <summary>One liability, whatever list it came from.</summary>
    internal sealed record Liability(
        string DebtId,
        string Type,
        double? Balance,
        CapabilityMatrix? Capabilities,
        string? AccountNumberLastFour,
        Address? BillingAddress);

    internal static IEnumerable<Liability> Liabilities(UserProfile profile)
    {
        foreach (var c in profile.CreditCards ?? Array.Empty<CreditCardResponse>())
        {
            if (c is null) continue;
            yield return new Liability(c.CreditCardId, DebtTypes.CreditCard, c.BalanceDetails?.OutstandingBalance, c.Capabilities,
                LastFour(c.CardProfile?.CreditCardNumberMasked), c.Creditor?.BillingAddress);
        }
        foreach (var l in profile.StudentLoans ?? Array.Empty<StudentLoanResponse>())
        {
            if (l is null) continue;
            yield return new Liability(l.StudentLoanId, DebtTypes.StudentLoan, l.BalanceDetails?.OutstandingBalance, l.Capabilities,
                l.LiabilityProfile?.AccountNumberLastFour, l.Creditor?.BillingAddress);
        }
        foreach (var l in profile.AutoLoans ?? Array.Empty<AutoLoanResponse>())
        {
            if (l is null) continue;
            yield return new Liability(l.AutoLoanId, DebtTypes.AutoLoan, l.BalanceDetails?.OutstandingBalance, l.Capabilities,
                l.LiabilityProfile?.AccountNumberLastFour, l.Creditor?.BillingAddress);
        }
        foreach (var l in profile.HomeLoans ?? Array.Empty<HomeLoanResponse>())
        {
            if (l is null) continue;
            yield return new Liability(l.HomeLoanId, DebtTypes.HomeLoan, l.BalanceDetails?.OutstandingBalance, l.Capabilities,
                l.LiabilityProfile?.AccountNumberLastFour, l.Creditor?.BillingAddress);
        }
        foreach (var l in profile.PersonalLoans ?? Array.Empty<PersonalLoanResponse>())
        {
            if (l is null) continue;
            yield return new Liability(l.PersonalLoanId, DebtTypes.PersonalLoan, l.BalanceDetails?.OutstandingBalance, l.Capabilities,
                l.LiabilityProfile?.AccountNumberLastFour, l.Creditor?.BillingAddress);
        }
        foreach (var l in profile.MiscellaneousLiabilities ?? Array.Empty<MiscellaneousLiabilityResponse>())
        {
            if (l is null) continue;
            yield return new Liability(l.MiscellaneousLiabilityId, DebtTypes.Other, l.BalanceDetails?.OutstandingBalance, l.Capabilities,
                l.LiabilityProfile?.AccountNumberLastFour, l.Creditor?.BillingAddress);
        }
    }

    private IReadOnlyList<DebtDto> Debts(UserProfile profile) => Liabilities(profile).Select(ToDto).ToList();

    private static Liability? FindDebt(UserProfile profile, string debtId) =>
        Liabilities(profile).FirstOrDefault(l => string.Equals(l.DebtId, debtId, StringComparison.Ordinal));

    private DebtDto ToDto(Liability debt) => new()
    {
        DebtId = debt.DebtId,
        Type = debt.Type,
        Balance = debt.Balance is { } b && !double.IsNaN(b) && !double.IsInfinity(b) ? Math.Round((decimal)b, 2) : null,
        CanBePaid = CanBePaid(debt.Capabilities),
        Missing = Missing(debt),
    };

    internal static bool CanBePaid(CapabilityMatrix? capabilities) =>
        capabilities?.Payments?.BillPayment?.Availability == Availability.Supported;

    /// <summary>The account details Spinwheel says the debt still needs before it can be paid.</summary>
    private IReadOnlyList<string> Missing(Liability debt)
    {
        var billPayment = debt.Capabilities?.Payments?.BillPayment;
        if (billPayment is null)
        {
            return Array.Empty<string>();
        }

        var missing = new List<string>();
        foreach (var fieldError in billPayment.FieldErrors ?? Array.Empty<FieldError>())
        {
            if (fieldError is null) continue;
            var name = DetailNameFor(fieldError.Field);
            if (name is null)
            {
                _logger.LogWarning("Debt {DebtId} reports a field Spinwheel needs that has no detail name: {Field} ({Error})",
                    debt.DebtId, fieldError.Field, fieldError.Error);
                continue;
            }
            if (!missing.Contains(name)) missing.Add(name);
        }

        if (billPayment.Availability == Availability.NotSupported
            && billPayment.Description == Description.AccountNumberVerificationFailed
            && !missing.Contains(DetailNames.AccountNumber))
        {
            missing.Add(DetailNames.AccountNumber);
        }
        return missing;
    }

    /// <summary>Maps a Spinwheel field code (e.g. <c>CREDIT_CARD_NUMBER</c>) to the feature-2 detail name.</summary>
    internal static string? DetailNameFor(string? field)
    {
        if (string.IsNullOrWhiteSpace(field)) return null;
        var f = field.ToUpperInvariant();
        if (f.Contains("EXPIR")) return DetailNames.CardExpiry;
        if (f.Contains("ADDRESS") || f.Contains("ZIP") || f.Contains("CITY") || f.Contains("STATE")) return DetailNames.BillingAddress;
        if (f.Contains("NUMBER") || f.Contains("ACCOUNT")) return DetailNames.AccountNumber;
        return null;
    }

    private static string? LastFour(string? masked)
    {
        if (string.IsNullOrEmpty(masked)) return null;
        var digits = new string(masked.Where(char.IsDigit).ToArray());
        return digits.Length >= 4 ? digits[^4..] : null;
    }
}

/// <summary>One debt of a feature-3 request.</summary>
public sealed class PayableDebtInput : DebtDetailsDto
{
    public string? DebtId { get; set; }
}

/// <summary>One debt of a feature-3 answer.</summary>
public sealed class PayableResult
{
    public string DebtId { get; set; } = string.Empty;
    public bool Saved { get; set; }
    public string? Reason { get; set; }
    public bool CanBePaid { get; set; }
}
