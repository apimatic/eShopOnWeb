using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.Extensions.Logging;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Debts;

/// <summary>One debt as the debt manager sees it, plus what the refresh flow needs to know about it.</summary>
public sealed record ResolvedDebt(
    string DebtId,
    string Type,
    decimal? Balance,
    bool CanBePaid,
    IReadOnlyList<string> Missing,
    bool RefreshEligible,
    bool RefreshExhausted)
{
    public DebtDto ToDto() => new()
    {
        DebtId = DebtId,
        Type = Type,
        Balance = Balance,
        CanBePaid = CanBePaid,
        Missing = Missing.ToList(),
    };
}

/// <summary>Flattens a Spinwheel user profile into the debt manager's single list of debts.</summary>
public static class DebtMapper
{
    private static readonly string[] MissingOrder =
        { DebtDetailNames.AccountNumber, DebtDetailNames.BillingAddress, DebtDetailNames.CardExpiry };

    public static List<ResolvedDebt> FromProfile(UserProfile profile, ILogger? logger = null)
    {
        var debts = new List<ResolvedDebt>();

        foreach (var card in profile.CreditCards ?? [])
        {
            if (card is null) continue;
            var realtime = card.Capabilities?.Data?.RealtimeBalance;
            debts.Add(Build(card.CreditCardId, DebtTypes.CreditCard, card.BalanceDetails?.OutstandingBalance,
                card.Capabilities, logger,
                refreshEligible: realtime?.Availability == Availability.Supported,
                refreshExhausted: realtime?.Description == Description.RefreshExhausted));
        }
        foreach (var loan in profile.StudentLoans ?? [])
        {
            if (loan is null) continue;
            debts.Add(Build(loan.StudentLoanId, DebtTypes.StudentLoan, loan.BalanceDetails?.OutstandingBalance, loan.Capabilities, logger));
        }
        foreach (var loan in profile.AutoLoans ?? [])
        {
            if (loan is null) continue;
            debts.Add(Build(loan.AutoLoanId, DebtTypes.AutoLoan, loan.BalanceDetails?.OutstandingBalance, loan.Capabilities, logger));
        }
        foreach (var loan in profile.HomeLoans ?? [])
        {
            if (loan is null) continue;
            debts.Add(Build(loan.HomeLoanId, DebtTypes.HomeLoan, loan.BalanceDetails?.OutstandingBalance, loan.Capabilities, logger));
        }
        foreach (var loan in profile.PersonalLoans ?? [])
        {
            if (loan is null) continue;
            debts.Add(Build(loan.PersonalLoanId, DebtTypes.PersonalLoan, loan.BalanceDetails?.OutstandingBalance, loan.Capabilities, logger));
        }
        foreach (var other in profile.MiscellaneousLiabilities ?? [])
        {
            if (other is null) continue;
            debts.Add(Build(other.MiscellaneousLiabilityId, DebtTypes.Other, other.BalanceDetails?.OutstandingBalance, other.Capabilities, logger));
        }

        return debts;
    }

    private static ResolvedDebt Build(string debtId, string type, double? balance, CapabilityMatrix? capabilities,
        ILogger? logger, bool refreshEligible = false, bool refreshExhausted = false)
    {
        var billPayment = capabilities?.Payments?.BillPayment;
        var canBePaid = billPayment?.Availability == Availability.Supported;
        var missing = billPayment is null ? new List<string>() : MissingDetails(billPayment, debtId, logger);
        return new ResolvedDebt(debtId, type, ToDollars(balance), canBePaid, missing, refreshEligible, refreshExhausted);
    }

    private static decimal? ToDollars(double? balance) =>
        balance is { } b && !double.IsNaN(b) && !double.IsInfinity(b)
            ? Math.Round((decimal)b, 2, MidpointRounding.AwayFromZero)
            : null;

    /// <summary>The account details Spinwheel says the debt still needs before it can be paid.</summary>
    public static List<string> MissingDetails(Capability billPayment, string debtId, ILogger? logger)
    {
        var missing = new HashSet<string>();

        if (billPayment.Description == Description.AccountNumberVerificationFailed)
        {
            missing.Add(DebtDetailNames.AccountNumber);
        }

        foreach (var fieldError in billPayment.FieldErrors ?? [])
        {
            if (fieldError?.Field is not { Length: > 0 } field) continue;
            var name = MapFieldName(field);
            if (name is null)
            {
                logger?.LogWarning("Spinwheel reported unmapped field error {Field} on debt {DebtId}", field, debtId);
                continue;
            }
            missing.Add(name);
        }

        return MissingOrder.Where(missing.Contains).ToList();
    }

    /// <summary>
    /// Maps a Spinwheel <c>fieldErrors[].field</c> name to the detail name feature 2 uses.
    /// <c>CREDIT_CARD_NUMBER</c> is the documented one; the rest are matched by what they name.
    /// </summary>
    public static string? MapFieldName(string field)
    {
        var f = field.ToUpperInvariant();
        if (f.Contains("CARD_NUMBER") || f.Contains("ACCOUNT_NUMBER")) return DebtDetailNames.AccountNumber;
        if (f.Contains("ADDRESS")) return DebtDetailNames.BillingAddress;
        if (f.Contains("EXPIR")) return DebtDetailNames.CardExpiry;
        return null;
    }
}
