using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>One Spinwheel liability together with the kind of liability it is.</summary>
public record SpinwheelDebt(string DebtId, SpinwheelLiabilityKind Kind, SpinwheelLiability Liability);

/// <summary>Translates Spinwheel's user/liability payloads into the debt manager's vocabulary.</summary>
public static class DebtMapper
{
    /// <summary>Every liability Spinwheel holds for the user, across all liability arrays.</summary>
    public static List<SpinwheelDebt> Flatten(SpinwheelUser user)
    {
        var debts = new List<SpinwheelDebt>();
        Add(debts, user.CreditCards, SpinwheelLiabilityKind.CreditCard, l => l.CreditCardId);
        Add(debts, user.StudentLoans, SpinwheelLiabilityKind.StudentLoan, l => l.StudentLoanId);
        Add(debts, user.AutoLoans, SpinwheelLiabilityKind.AutoLoan, l => l.AutoLoanId);
        Add(debts, user.HomeLoans, SpinwheelLiabilityKind.HomeLoan, l => l.HomeLoanId);
        Add(debts, user.PersonalLoans, SpinwheelLiabilityKind.PersonalLoan, l => l.PersonalLoanId);
        Add(debts, user.MiscellaneousLiabilities, SpinwheelLiabilityKind.MiscellaneousLiability, l => l.MiscellaneousLiabilityId);
        return debts;
    }

    public static SpinwheelDebt? Find(SpinwheelUser user, string debtId) =>
        Flatten(user).FirstOrDefault(d => string.Equals(d.DebtId, debtId, StringComparison.OrdinalIgnoreCase));

    public static List<DebtDto> ToDtos(SpinwheelUser user) => Flatten(user).Select(ToDto).ToList();

    public static DebtDto ToDto(SpinwheelDebt debt) => new()
    {
        DebtId = debt.DebtId,
        Type = TypeName(debt.Kind),
        Balance = Balance(debt.Liability),
        CanBePaid = CanBePaid(debt.Liability),
        Missing = Missing(debt.Liability)
    };

    public static string TypeName(SpinwheelLiabilityKind kind) => kind switch
    {
        SpinwheelLiabilityKind.CreditCard => DebtTypes.CreditCard,
        SpinwheelLiabilityKind.StudentLoan => DebtTypes.StudentLoan,
        SpinwheelLiabilityKind.AutoLoan => DebtTypes.AutoLoan,
        SpinwheelLiabilityKind.HomeLoan => DebtTypes.HomeLoan,
        SpinwheelLiabilityKind.PersonalLoan => DebtTypes.PersonalLoan,
        _ => DebtTypes.Other
    };

    /// <summary>
    /// Spinwheel reports amounts in dollars. The current outstanding balance is preferred; when Spinwheel
    /// has none, the latest statement balance (or principal) stands in for it.
    /// </summary>
    public static decimal Balance(SpinwheelLiability liability)
    {
        var balance = liability.BalanceDetails?.OutstandingBalance
            ?? liability.StatementSummary?.StatementBalance
            ?? liability.StatementSummary?.PrincipalBalance
            ?? 0m;
        return Math.Round(balance, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>A debt can be paid when Spinwheel's capability matrix marks bill payment as SUPPORTED.</summary>
    public static bool CanBePaid(SpinwheelLiability liability) =>
        string.Equals(liability.Capabilities?.Payments?.BillPayment?.Availability, SpinwheelCapability.Supported,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The account details Spinwheel says the debt still needs before it can be paid:
    /// the field errors on a FIELD_ERROR bill-payment capability, plus the account number when Spinwheel
    /// reports ACCOUNT_NUMBER_VERIFICATION_FAILED (resolved by supplying the account number again).
    /// </summary>
    public static List<string> Missing(SpinwheelLiability liability)
    {
        var billPayment = liability.Capabilities?.Payments?.BillPayment;
        var missing = new List<string>();
        if (billPayment is null)
        {
            return missing;
        }

        if (string.Equals(billPayment.Availability, SpinwheelCapability.FieldError, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var fieldError in billPayment.FieldErrors ?? new List<SpinwheelFieldError>())
            {
                var name = DetailName(fieldError.Field);
                if (name is not null && !missing.Contains(name))
                {
                    missing.Add(name);
                }
            }
        }
        else if (string.Equals(billPayment.Availability, SpinwheelCapability.NotSupported, StringComparison.OrdinalIgnoreCase)
                 && string.Equals(billPayment.Description, "ACCOUNT_NUMBER_VERIFICATION_FAILED", StringComparison.OrdinalIgnoreCase))
        {
            missing.Add(DebtDetailNames.AccountNumber);
        }

        return missing;
    }

    /// <summary>Maps a Spinwheel field-error field (e.g. CREDIT_CARD_NUMBER, ACCOUNT_NUMBER) to the API's detail name.</summary>
    public static string? DetailName(string? spinwheelField)
    {
        if (string.IsNullOrWhiteSpace(spinwheelField))
        {
            return null;
        }

        var field = spinwheelField.Trim().ToUpperInvariant();
        if (field.Contains("ADDRESS"))
        {
            return DebtDetailNames.BillingAddress;
        }

        if (field.Contains("EXPIR"))
        {
            return DebtDetailNames.CardExpiry;
        }

        if (field.Contains("NUMBER"))
        {
            return DebtDetailNames.AccountNumber;
        }

        return null;
    }

    /// <summary>Spinwheel offers real-time balance refreshes for credit cards whose realtimeBalance capability is SUPPORTED.</summary>
    public static bool SupportsBalanceRefresh(SpinwheelDebt debt) =>
        debt.Kind == SpinwheelLiabilityKind.CreditCard
        && string.Equals(debt.Liability.Capabilities?.Data?.RealtimeBalance?.Availability, SpinwheelCapability.Supported,
            StringComparison.OrdinalIgnoreCase);

    private static void Add(List<SpinwheelDebt> debts, List<SpinwheelLiability>? liabilities, SpinwheelLiabilityKind kind,
        Func<SpinwheelLiability, string?> idOf)
    {
        if (liabilities is null)
        {
            return;
        }

        foreach (var liability in liabilities)
        {
            var id = idOf(liability);
            if (!string.IsNullOrWhiteSpace(id))
            {
                debts.Add(new SpinwheelDebt(id, kind, liability));
            }
        }
    }
}
