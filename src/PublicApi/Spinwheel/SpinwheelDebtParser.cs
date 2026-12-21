using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Parses the "data" object of a Spinwheel GET /v1/users response into normalized
/// <see cref="SpinwheelDebt"/> items. Kept free of HTTP concerns so it can be unit tested.
/// </summary>
public static class SpinwheelDebtParser
{
    private static readonly DebtType[] AllTypes =
    {
        DebtType.CreditCard, DebtType.StudentLoan, DebtType.AutoLoan,
        DebtType.HomeLoan, DebtType.PersonalLoan, DebtType.Other
    };

    public static IReadOnlyList<SpinwheelDebt> ParseUserData(JsonElement data)
    {
        var debts = new List<SpinwheelDebt>();
        if (data.ValueKind != JsonValueKind.Object)
        {
            return debts;
        }

        foreach (var type in AllTypes)
        {
            if (!data.TryGetProperty(type.SpinwheelCollectionName(), out var array) ||
                array.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var element in array.EnumerateArray())
            {
                var debt = ParseLiability(type, element);
                if (debt is not null)
                {
                    debts.Add(debt);
                }
            }
        }

        return debts;
    }

    private static SpinwheelDebt? ParseLiability(DebtType type, JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!element.TryGetProperty(type.SpinwheelIdField(), out var idProp) ||
            idProp.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        var debtId = idProp.GetString();
        if (string.IsNullOrWhiteSpace(debtId))
        {
            return null;
        }

        var balance = ReadBalance(element);
        ReadCapabilities(element, out var canBePaid, out var missing, out var supportsRefresh);

        return new SpinwheelDebt
        {
            DebtId = debtId!,
            Type = type,
            Balance = balance,
            CanBePaid = canBePaid,
            Missing = missing,
            SupportsBalanceRefresh = supportsRefresh
        };
    }

    private static decimal ReadBalance(JsonElement element)
    {
        if (element.TryGetProperty("balanceDetails", out var balanceDetails) &&
            balanceDetails.ValueKind == JsonValueKind.Object &&
            balanceDetails.TryGetProperty("outstandingBalance", out var outstanding) &&
            outstanding.ValueKind == JsonValueKind.Number &&
            outstanding.TryGetDecimal(out var value))
        {
            return value;
        }
        return 0m;
    }

    private static void ReadCapabilities(JsonElement element, out bool canBePaid,
        out IReadOnlyList<string> missing, out bool supportsRefresh)
    {
        canBePaid = false;
        supportsRefresh = false;
        var missingList = new List<string>();
        missing = missingList;

        if (!element.TryGetProperty("capabilities", out var capabilities) ||
            capabilities.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (capabilities.TryGetProperty("payments", out var payments) &&
            payments.ValueKind == JsonValueKind.Object &&
            payments.TryGetProperty("billPayment", out var billPayment) &&
            billPayment.ValueKind == JsonValueKind.Object)
        {
            var availability = ReadString(billPayment, "availability");
            if (string.Equals(availability, "SUPPORTED", StringComparison.OrdinalIgnoreCase))
            {
                canBePaid = true;
            }
            else if (string.Equals(availability, "FIELD_ERROR", StringComparison.OrdinalIgnoreCase))
            {
                AddMissingFields(billPayment, missingList);
            }
        }

        if (capabilities.TryGetProperty("data", out var dataCaps) &&
            dataCaps.ValueKind == JsonValueKind.Object &&
            dataCaps.TryGetProperty("realtimeBalance", out var realtimeBalance) &&
            realtimeBalance.ValueKind == JsonValueKind.Object)
        {
            var availability = ReadString(realtimeBalance, "availability");
            supportsRefresh = string.Equals(availability, "SUPPORTED", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void AddMissingFields(JsonElement billPayment, List<string> missing)
    {
        if (!billPayment.TryGetProperty("fieldErrors", out var fieldErrors) ||
            fieldErrors.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var fieldError in fieldErrors.EnumerateArray())
        {
            if (fieldError.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var field = ReadString(fieldError, "field");
            var mapped = MapMissingField(field);
            if (mapped is not null && !missing.Contains(mapped))
            {
                missing.Add(mapped);
            }
        }
    }

    // Spinwheel reports missing payment prerequisites as field errors. Both the account
    // number and the (equivalent) credit card number map to the shopper-facing "accountNumber".
    private static string? MapMissingField(string? field) => field switch
    {
        "ACCOUNT_NUMBER" => "accountNumber",
        "CREDIT_CARD_NUMBER" => "accountNumber",
        _ => null
    };

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
