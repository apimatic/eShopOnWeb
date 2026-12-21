using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.DebtManager;

/// <summary>Flattens the six Spinwheel liability arrays of a user into the shopper's one list of debts.</summary>
public static class DebtMapper
{
    public static IReadOnlyList<DebtView> ToDebts(UserProfile profile, ILogger? logger = null)
    {
        var debts = new List<DebtView>();

        foreach (var card in profile.CreditCards ?? [])
        {
            if (card is null) continue;
            debts.Add(Build(card.CreditCardId, DebtKind.CreditCard,
                card.BalanceDetails?.OutstandingBalance ?? card.StatementSummary?.StatementBalance,
                card.Capabilities, LastFour(card.CardProfile?.CreditCardNumberMasked), card.Creditor, logger));
        }
        foreach (var loan in profile.StudentLoans ?? [])
        {
            if (loan is null) continue;
            debts.Add(Build(loan.StudentLoanId, DebtKind.StudentLoan,
                loan.BalanceDetails?.OutstandingBalance ?? loan.StatementSummary?.StatementBalance,
                loan.Capabilities, loan.LiabilityProfile?.AccountNumberLastFour, loan.Creditor, logger));
        }
        foreach (var loan in profile.AutoLoans ?? [])
        {
            if (loan is null) continue;
            debts.Add(Build(loan.AutoLoanId, DebtKind.AutoLoan,
                loan.BalanceDetails?.OutstandingBalance ?? loan.StatementSummary?.StatementBalance,
                loan.Capabilities, loan.LiabilityProfile?.AccountNumberLastFour, loan.Creditor, logger));
        }
        foreach (var loan in profile.HomeLoans ?? [])
        {
            if (loan is null) continue;
            debts.Add(Build(loan.HomeLoanId, DebtKind.HomeLoan,
                loan.BalanceDetails?.OutstandingBalance ?? loan.StatementSummary?.StatementBalance,
                loan.Capabilities, loan.LiabilityProfile?.AccountNumberLastFour, loan.Creditor, logger));
        }
        foreach (var loan in profile.PersonalLoans ?? [])
        {
            if (loan is null) continue;
            debts.Add(Build(loan.PersonalLoanId, DebtKind.PersonalLoan,
                loan.BalanceDetails?.OutstandingBalance ?? loan.StatementSummary?.StatementBalance,
                loan.Capabilities, loan.LiabilityProfile?.AccountNumberLastFour, loan.Creditor, logger));
        }
        foreach (var other in profile.MiscellaneousLiabilities ?? [])
        {
            if (other is null) continue;
            debts.Add(Build(other.MiscellaneousLiabilityId, DebtKind.Other,
                other.BalanceDetails?.OutstandingBalance ?? other.StatementSummary?.StatementBalance,
                other.Capabilities, other.LiabilityProfile?.AccountNumberLastFour, other.Creditor, logger));
        }

        return debts;
    }

    private static DebtView Build(string debtId, DebtKind kind, double? balance, CapabilityMatrix? capabilities,
        string? accountNumberLastFour, Creditor? creditor, ILogger? logger)
    {
        var billPayment = capabilities?.Payments?.BillPayment;
        var realtimeBalance = capabilities?.Data?.RealtimeBalance;

        return new DebtView(
            DebtId: debtId,
            Kind: kind,
            Balance: balance is { } b && !double.IsNaN(b) && !double.IsInfinity(b)
                ? Math.Round((decimal)b, 2, MidpointRounding.AwayFromZero)
                : null,
            CanBePaid: billPayment is not null && billPayment.Availability == Availability.Supported,
            Missing: MissingDetails(debtId, billPayment, logger),
            // Spinwheel takes a real-time balance request for credit cards only.
            BalanceRefreshSupported: kind == DebtKind.CreditCard
                && realtimeBalance is not null && realtimeBalance.Availability == Availability.Supported,
            BalanceRecentlyRefreshed: kind == DebtKind.CreditCard
                && realtimeBalance is not null && realtimeBalance.Availability == Availability.NotSupported
                && realtimeBalance.Description is not null && realtimeBalance.Description == Description.RefreshExhausted,
            AccountNumberLastFour: accountNumberLastFour,
            BillingLine1: creditor?.BillingAddress?.AddressLine1,
            BillingZip: creditor?.BillingAddress?.Zip);
    }

    /// <summary>The details Spinwheel says bill payment still needs, by the names the shopper app uses.</summary>
    public static IReadOnlyList<string> MissingDetails(string debtId, Capability? billPayment, ILogger? logger)
    {
        if (billPayment is null)
        {
            return [];
        }

        var missing = new List<string>();
        if (billPayment.Availability == Availability.FieldError)
        {
            foreach (var fieldError in billPayment.FieldErrors ?? [])
            {
                if (fieldError is null) continue;
                var name = DetailNameFor(fieldError.Field);
                if (name is null)
                {
                    logger?.LogWarning("Debt {DebtId}: Spinwheel field error on unmapped field {Field} ({Error}).",
                        debtId, fieldError.Field, fieldError.Error);
                    continue;
                }
                if (!missing.Contains(name)) missing.Add(name);
            }
        }
        else if (billPayment.Availability == Availability.NotSupported
                 && billPayment.Description is not null
                 && billPayment.Description == Description.AccountNumberVerificationFailed)
        {
            missing.Add(DetailNames.AccountNumber);
        }
        return missing;
    }

    /// <summary>
    /// Maps a Spinwheel field-error name onto a feature-2 detail name. Only <c>CREDIT_CARD_NUMBER</c> is documented;
    /// the others are matched by the word they carry.
    /// </summary>
    public static string? DetailNameFor(string? field)
    {
        if (string.IsNullOrWhiteSpace(field)) return null;
        var f = field.ToUpperInvariant();
        if (f.Contains("EXPIR")) return DetailNames.CardExpiry;
        if (f.Contains("NUMBER")) return DetailNames.AccountNumber;
        if (f.Contains("ADDRESS") || f.Contains("ZIP") || f.Contains("CITY") || f.Contains("STATE"))
            return DetailNames.BillingAddress;
        return null;
    }

    private static string? LastFour(string? masked)
    {
        if (string.IsNullOrWhiteSpace(masked)) return null;
        var digits = new string(masked.Where(char.IsDigit).ToArray());
        return digits.Length >= 4 ? digits[^4..] : null;
    }
}
