using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>A liability found in a Spinwheel user profile.</summary>
public sealed record SpinwheelDebt(DebtKind Kind, string DebtId, JsonObject Liability);

/// <summary>Reads the debts out of a Spinwheel GET /v1/users profile.</summary>
public static class DebtProfileMapper
{
    private const string Supported = "SUPPORTED";

    public static IReadOnlyList<SpinwheelDebt> ReadDebts(JsonObject profile)
    {
        var debts = new List<SpinwheelDebt>();
        foreach (var kind in DebtKind.All)
        {
            if (profile[kind.ProfileArray] is not JsonArray items) continue;
            foreach (var item in items.OfType<JsonObject>())
            {
                var id = Text(item[kind.IdProperty]);
                if (!string.IsNullOrWhiteSpace(id))
                {
                    debts.Add(new SpinwheelDebt(kind, id, item));
                }
            }
        }
        return debts;
    }

    public static SpinwheelDebt? Find(JsonObject profile, string debtId) =>
        ReadDebts(profile).FirstOrDefault(d => string.Equals(d.DebtId, debtId, StringComparison.OrdinalIgnoreCase));

    public static DebtDto ToDto(SpinwheelDebt debt) => new()
    {
        DebtId = debt.DebtId,
        Type = debt.Kind.Type,
        Balance = Balance(debt.Liability),
        CanBePaid = CanBePaid(debt.Liability),
        Missing = Missing(debt.Liability).ToList()
    };

    /// <summary>A debt can be paid when its capabilities matrix says bill payment is SUPPORTED.</summary>
    public static bool CanBePaid(JsonObject liability) =>
        Text(liability["capabilities"]?["payments"]?["billPayment"]?["availability"]) == Supported;

    /// <summary>A balance refresh is only possible for credit cards whose real-time balance capability is SUPPORTED.</summary>
    public static bool SupportsBalanceRefresh(SpinwheelDebt debt) =>
        debt.Kind == DebtKind.CreditCard &&
        Text(debt.Liability["capabilities"]?["data"]?["realtimeBalance"]?["availability"]) == Supported;

    /// <summary>
    /// The account details Spinwheel says are needed before bill payment: the fieldErrors of a FIELD_ERROR
    /// billPayment capability, and an account number that failed the creditor's verification.
    /// </summary>
    public static IEnumerable<string> Missing(JsonObject liability)
    {
        var billPayment = liability["capabilities"]?["payments"]?["billPayment"];
        var missing = new List<string>();
        if (billPayment == null) return missing;

        if (billPayment["fieldErrors"] is JsonArray fieldErrors)
        {
            foreach (var fieldError in fieldErrors)
            {
                var name = DetailForField(Text(fieldError?["field"]));
                if (name != null && !missing.Contains(name)) missing.Add(name);
            }
        }

        if (Text(billPayment["description"]) == "ACCOUNT_NUMBER_VERIFICATION_FAILED" &&
            !missing.Contains(DebtDetailNames.AccountNumber))
        {
            missing.Add(DebtDetailNames.AccountNumber);
        }

        return missing;
    }

    /// <summary>Maps a Spinwheel fieldErrors[].field (CREDIT_CARD_NUMBER, ACCOUNT_NUMBER, ...) to the detail name the app uses.</summary>
    public static string? DetailForField(string? field)
    {
        if (string.IsNullOrWhiteSpace(field)) return null;
        var f = field.ToUpperInvariant();
        if (f.Contains("ADDRESS")) return DebtDetailNames.BillingAddress;
        if (f.Contains("EXPIR")) return DebtDetailNames.CardExpiry;
        if (f.Contains("NUMBER")) return DebtDetailNames.AccountNumber;
        return null;
    }

    private static decimal? Balance(JsonObject liability) =>
        Number(liability["balanceDetails"]?["outstandingBalance"])
        ?? Number(liability["statementSummary"]?["statementBalance"]);

    private static decimal? Number(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<decimal>(out var d)) return d;
        if (value.TryGetValue<double>(out var db)) return (decimal)db;
        if (value.TryGetValue<string>(out var s) && decimal.TryParse(s, System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    internal static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;
}
