using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

/// <summary>
/// Translates Spinwheel's liability nodes into the debt manager's own model.
/// </summary>
internal static class DebtMapper
{
    private const string Supported = "SUPPORTED";

    internal static List<ResolvedLiability> ToResolvedLiabilities(UserData user)
    {
        var result = new List<ResolvedLiability>();
        AddRange(result, user.CreditCards, DebtKind.CreditCard, n => n.CreditCardId);
        AddRange(result, user.StudentLoans, DebtKind.StudentLoan, n => n.StudentLoanId);
        AddRange(result, user.AutoLoans, DebtKind.AutoLoan, n => n.AutoLoanId);
        AddRange(result, user.HomeLoans, DebtKind.HomeLoan, n => n.HomeLoanId);
        AddRange(result, user.PersonalLoans, DebtKind.PersonalLoan, n => n.PersonalLoanId);
        AddRange(result, user.MiscellaneousLiabilities, DebtKind.Other, n => n.MiscellaneousLiabilityId);
        return result;
    }

    private static void AddRange(
        List<ResolvedLiability> target,
        List<LiabilityNode>? nodes,
        DebtKind kind,
        Func<LiabilityNode, string?> idSelector)
    {
        if (nodes is null) return;
        foreach (var node in nodes)
        {
            var id = idSelector(node);
            if (string.IsNullOrEmpty(id)) continue;
            target.Add(Resolve(id, kind, node));
        }
    }

    private static ResolvedLiability Resolve(string id, DebtKind kind, LiabilityNode node)
    {
        var billPayment = node.Capabilities?.Payments?.BillPayment;
        var canBePaid = string.Equals(billPayment?.Availability, Supported, StringComparison.OrdinalIgnoreCase);

        var missing = new List<string>();
        if (billPayment?.FieldErrors is { Count: > 0 } fieldErrors)
        {
            foreach (var fe in fieldErrors)
            {
                var name = MapFieldToDetailName(fe.Field);
                if (name is not null && !missing.Contains(name))
                    missing.Add(name);
            }
        }

        var realtime = node.Capabilities?.Data?.RealtimeBalance?.Availability;
        var supportsRefresh = kind == DebtKind.CreditCard &&
            string.Equals(realtime, Supported, StringComparison.OrdinalIgnoreCase);

        return new ResolvedLiability
        {
            DebtId = id,
            Kind = kind,
            Balance = node.BalanceDetails?.OutstandingBalance ?? 0m,
            CanBePaid = canBePaid,
            Missing = missing,
            SupportsRefresh = supportsRefresh
        };
    }

    /// <summary>
    /// Maps a Spinwheel billPayment field-error field onto the detail name feature 2 uses.
    /// Spinwheel only reports account-number field errors.
    /// </summary>
    private static string? MapFieldToDetailName(string? field) => field switch
    {
        "CREDIT_CARD_NUMBER" => "accountNumber",
        "ACCOUNT_NUMBER" => "accountNumber",
        _ => null
    };

    internal static ResolvedLiability? FindById(IEnumerable<ResolvedLiability> liabilities, string debtId) =>
        liabilities.FirstOrDefault(l => string.Equals(l.DebtId, debtId, StringComparison.OrdinalIgnoreCase));
}
