using System.Collections.Generic;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

/// <summary>The six debt types, each mapped to the task's vocabulary and its Spinwheel update operation.</summary>
public enum DebtType
{
    CreditCard,
    StudentLoan,
    AutoLoan,
    HomeLoan,
    PersonalLoan,
    Other
}

/// <summary>A debt resolved from a Spinwheel user profile: its type, Spinwheel id, and the projected DTO.</summary>
public sealed class ResolvedDebt
{
    public DebtType Type { get; init; }
    public string Id { get; init; } = string.Empty;
    public DebtDto Dto { get; init; } = new();
}

/// <summary>
/// Projects a Spinwheel <see cref="UserProfile"/> onto the debt-manager DTOs. Pure: no SDK calls, no I/O.
/// </summary>
public static class DebtMapping
{
    public static string TypeName(DebtType type) => type switch
    {
        DebtType.CreditCard => "creditCard",
        DebtType.StudentLoan => "studentLoan",
        DebtType.AutoLoan => "autoLoan",
        DebtType.HomeLoan => "homeLoan",
        DebtType.PersonalLoan => "personalLoan",
        _ => "other"
    };

    public static IReadOnlyList<ResolvedDebt> MapDebts(UserProfile profile)
    {
        var debts = new List<ResolvedDebt>();

        if (profile.CreditCards != null)
            foreach (var c in profile.CreditCards)
                debts.Add(Build(DebtType.CreditCard, c.CreditCardId, c.BalanceDetails?.OutstandingBalance, c.Capabilities));

        if (profile.StudentLoans != null)
            foreach (var s in profile.StudentLoans)
                debts.Add(Build(DebtType.StudentLoan, s.StudentLoanId, s.BalanceDetails.OutstandingBalance, s.Capabilities));

        if (profile.AutoLoans != null)
            foreach (var a in profile.AutoLoans)
                debts.Add(Build(DebtType.AutoLoan, a.AutoLoanId, a.BalanceDetails.OutstandingBalance, a.Capabilities));

        if (profile.HomeLoans != null)
            foreach (var h in profile.HomeLoans)
                debts.Add(Build(DebtType.HomeLoan, h.HomeLoanId, h.BalanceDetails.OutstandingBalance, h.Capabilities));

        if (profile.PersonalLoans != null)
            foreach (var p in profile.PersonalLoans)
                debts.Add(Build(DebtType.PersonalLoan, p.PersonalLoanId, p.BalanceDetails.OutstandingBalance, p.Capabilities));

        if (profile.MiscellaneousLiabilities != null)
            foreach (var m in profile.MiscellaneousLiabilities)
                debts.Add(Build(DebtType.Other, m.MiscellaneousLiabilityId, m.BalanceDetails.OutstandingBalance, m.Capabilities));

        return debts;
    }

    private static ResolvedDebt Build(DebtType type, string id, double? balance, CapabilityMatrix? capabilities)
    {
        var billPayment = capabilities?.Payments?.BillPayment;
        var canBePaid = billPayment != null && billPayment.Availability == Availability.Supported;

        return new ResolvedDebt
        {
            Type = type,
            Id = id,
            Dto = new DebtDto
            {
                DebtId = id,
                Type = TypeName(type),
                Balance = balance,
                CanBePaid = canBePaid,
                Missing = MapMissing(billPayment?.FieldErrors)
            }
        };
    }

    /// <summary>
    /// Translates Spinwheel bill-payment field-error codes into the names the save-details feature uses.
    /// Unrecognised codes are passed through verbatim rather than dropped, so the shopper still learns the
    /// debt needs something. The order of first appearance is preserved and duplicates are removed.
    /// </summary>
    public static List<string> MapMissing(IReadOnlyList<FieldError>? fieldErrors)
    {
        var result = new List<string>();
        if (fieldErrors == null)
            return result;

        foreach (var fe in fieldErrors)
        {
            var name = MapFieldCode(fe.Field);
            if (!result.Contains(name))
                result.Add(name);
        }

        return result;
    }

    /// <summary>
    /// Maps one Spinwheel field-error code to a save-details field name. Defensive: the full code vocabulary
    /// is not enumerated in the SDK, so matching is by substring and any unrecognised code is returned as-is.
    /// </summary>
    public static string MapFieldCode(string code)
    {
        var c = (code ?? string.Empty).ToUpperInvariant();

        if (c.Contains("EXPIR"))
            return "cardExpiry";

        if (c.Contains("ADDRESS") || c.Contains("BILLING") || c.Contains("ZIP")
            || c.Contains("STATE") || c.Contains("CITY") || c.Contains("POSTAL"))
            return "billingAddress";

        if (c.Contains("ACCOUNT") || c.Contains("CARD_NUMBER") || c.Contains("NUMBER"))
            return "accountNumber";

        // Unknown code: pass it through verbatim rather than lose it.
        return code ?? string.Empty;
    }
}
