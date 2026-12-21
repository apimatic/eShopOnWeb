using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using SpinwheelApi.Models;
using Availability = SpinwheelApi.Models.Enums.Availability;
using CapabilityDescription = SpinwheelApi.Models.Enums.Description;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>One liability from a Spinwheel user, flattened across the six liability lists.</summary>
public sealed record Liability(string DebtId, DebtKind Kind, double? Balance, CapabilityMatrix? Capabilities);

/// <summary>Turns a Spinwheel user into the shopper's debt list.</summary>
public static class DebtProjection
{
    public static IReadOnlyList<Liability> Liabilities(UserProfile profile)
    {
        var all = new List<Liability>();
        foreach (var card in profile.CreditCards ?? [])
        {
            if (card is null) continue;
            all.Add(new Liability(card.CreditCardId, DebtKind.CreditCard, card.BalanceDetails?.OutstandingBalance, card.Capabilities));
        }
        foreach (var loan in profile.StudentLoans ?? [])
        {
            if (loan is null) continue;
            all.Add(new Liability(loan.StudentLoanId, DebtKind.StudentLoan, loan.BalanceDetails?.OutstandingBalance, loan.Capabilities));
        }
        foreach (var loan in profile.AutoLoans ?? [])
        {
            if (loan is null) continue;
            all.Add(new Liability(loan.AutoLoanId, DebtKind.AutoLoan, loan.BalanceDetails?.OutstandingBalance, loan.Capabilities));
        }
        foreach (var loan in profile.HomeLoans ?? [])
        {
            if (loan is null) continue;
            all.Add(new Liability(loan.HomeLoanId, DebtKind.HomeLoan, loan.BalanceDetails?.OutstandingBalance, loan.Capabilities));
        }
        foreach (var loan in profile.PersonalLoans ?? [])
        {
            if (loan is null) continue;
            all.Add(new Liability(loan.PersonalLoanId, DebtKind.PersonalLoan, loan.BalanceDetails?.OutstandingBalance, loan.Capabilities));
        }
        foreach (var other in profile.MiscellaneousLiabilities ?? [])
        {
            if (other is null) continue;
            all.Add(new Liability(other.MiscellaneousLiabilityId, DebtKind.Other, other.BalanceDetails?.OutstandingBalance, other.Capabilities));
        }
        return all;
    }

    public static Liability? Find(IEnumerable<Liability> liabilities, string debtId) =>
        liabilities.FirstOrDefault(l => string.Equals(l.DebtId, debtId, StringComparison.Ordinal));

    public static List<DebtDto> ToDtos(IEnumerable<Liability> liabilities, ILogger logger) =>
        liabilities.Select(l => ToDto(l, logger)).ToList();

    public static DebtDto ToDto(Liability liability, ILogger logger) => new()
    {
        DebtId = liability.DebtId,
        Type = liability.Kind.ToApiName(),
        Balance = liability.Balance is { } balance && double.IsFinite(balance) ? (decimal)balance : null,
        CanBePaid = CanBePaid(liability),
        Missing = Missing(liability, logger),
    };

    public static bool CanBePaid(Liability liability) =>
        liability.Capabilities?.Payments?.BillPayment is { } billPayment && billPayment.Availability == Availability.Supported;

    /// <summary>A credit card whose real-time balance capability is supported (the only balance refresh Spinwheel offers).</summary>
    public static bool SupportsBalanceRefresh(Liability liability) =>
        liability.Kind == DebtKind.CreditCard
        && liability.Capabilities?.Data?.RealtimeBalance is { } realtimeBalance
        && realtimeBalance.Availability == Availability.Supported;

    /// <summary>The account details Spinwheel's bill-payment capability says the debt still needs.</summary>
    public static List<string> Missing(Liability liability, ILogger logger)
    {
        var missing = new List<string>();
        var billPayment = liability.Capabilities?.Payments?.BillPayment;
        if (billPayment is null)
        {
            return missing;
        }

        if (billPayment.Availability == Availability.FieldError)
        {
            foreach (var fieldError in billPayment.FieldErrors ?? [])
            {
                if (fieldError is null) continue;
                var name = MapFieldName(fieldError.Field);
                if (name is null)
                {
                    logger.LogWarning("Spinwheel reported an unmapped bill-payment field {Field} on debt {DebtId}", fieldError.Field, liability.DebtId);
                    continue;
                }
                if (!missing.Contains(name))
                {
                    missing.Add(name);
                }
            }
        }
        else if (billPayment.Availability == Availability.NotSupported
                 && billPayment.Description is { } description
                 && description == CapabilityDescription.AccountNumberVerificationFailed)
        {
            missing.Add(DetailNames.AccountNumber);
        }

        return missing;
    }

    /// <summary>
    /// Maps Spinwheel's field-error names onto the detail names the API uses. <c>CREDIT_CARD_NUMBER</c> is the documented
    /// value; others are matched by what they name.
    /// </summary>
    public static string? MapFieldName(string? field)
    {
        if (string.IsNullOrWhiteSpace(field))
        {
            return null;
        }

        var upper = field.ToUpperInvariant();
        if (upper.Contains("EXPIR"))
        {
            return DetailNames.CardExpiry;
        }
        if (upper.Contains("ADDRESS") || upper.Contains("ZIP") || upper.Contains("CITY") || upper.Contains("STATE"))
        {
            return DetailNames.BillingAddress;
        }
        if (upper.Contains("NUMBER"))
        {
            return DetailNames.AccountNumber;
        }
        return null;
    }
}
