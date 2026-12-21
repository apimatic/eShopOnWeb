using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Validates shopper-supplied account details and builds the Spinwheel liability
/// update request body appropriate to the debt's type. Each Spinwheel liability
/// type accepts a different subset of details, so unsupported combinations are
/// rejected here with a reason rather than sent upstream.
/// </summary>
public static class DebtDetailsBodyBuilder
{
    private static readonly Regex CardExpiryPattern = new(@"^(0[1-9]|1[0-2])/([0-9]{4})$", RegexOptions.Compiled);
    private static readonly Regex DigitsOnly = new(@"^[0-9]+$", RegexOptions.Compiled);
    private static readonly Regex ZipPattern = new(@"^[0-9]{5}$", RegexOptions.Compiled);

    private static readonly HashSet<string> States = new(new[]
    {
        "AL","AK","AZ","AR","CA","CO","CT","DC","DE","FL","GA","HI","ID","IL","IN","IA","KS","KY","LA",
        "ME","MD","MA","MI","MN","MS","MO","MT","NE","NV","NH","NJ","NM","NY","NC","ND","OH","OK","OR",
        "PA","RI","SC","SD","TN","TX","UT","VT","VA","WA","WV","WI","WY"
    });

    /// <summary>
    /// Builds the request body for the given type, or returns false with a reason.
    /// </summary>
    public static bool TryBuild(DebtType type, DebtDetailsInput input, out object body, out string error)
    {
        body = null!;
        error = string.Empty;

        if (input is null || input.IsEmpty)
        {
            error = "No account details were supplied.";
            return false;
        }

        var hasAccountNumber = !string.IsNullOrWhiteSpace(input.AccountNumber);
        var hasBillingAddress = input.BillingAddress is not null && input.BillingAddress.HasAnyValue;
        var hasCardExpiry = !string.IsNullOrWhiteSpace(input.CardExpiry);

        switch (type)
        {
            case DebtType.CreditCard:
                return TryBuildCreditCard(input, hasAccountNumber, hasBillingAddress, hasCardExpiry, out body, out error);
            case DebtType.StudentLoan:
                return TryBuildStudentLoan(input, hasAccountNumber, hasBillingAddress, hasCardExpiry, out body, out error);
            default:
                return TryBuildLoan(type, input, hasAccountNumber, hasBillingAddress, hasCardExpiry, out body, out error);
        }
    }

    private static bool TryBuildCreditCard(DebtDetailsInput input, bool hasAccountNumber, bool hasBillingAddress,
        bool hasCardExpiry, out object body, out string error)
    {
        body = null!;
        error = string.Empty;

        if (hasBillingAddress)
        {
            error = "A billing address is not supported for credit cards.";
            return false;
        }

        if (!hasAccountNumber && !hasCardExpiry)
        {
            error = "Provide an account number or a card expiry for a credit card.";
            return false;
        }

        var cardProfile = new Dictionary<string, object>();

        if (hasAccountNumber)
        {
            var accountNumber = input.AccountNumber!.Trim();
            if (!DigitsOnly.IsMatch(accountNumber))
            {
                error = "A credit card account number must contain digits only.";
                return false;
            }
            cardProfile["accountNumber"] = accountNumber;
        }

        if (hasCardExpiry)
        {
            if (!TryParseCardExpiry(input.CardExpiry!, out var month, out var year))
            {
                error = "Card expiry must be in MM/YYYY form.";
                return false;
            }
            cardProfile["expirationDate"] = new Dictionary<string, object> { ["month"] = month, ["year"] = year };
        }

        body = new Dictionary<string, object> { ["cardProfile"] = cardProfile };
        return true;
    }

    private static bool TryBuildStudentLoan(DebtDetailsInput input, bool hasAccountNumber, bool hasBillingAddress,
        bool hasCardExpiry, out object body, out string error)
    {
        body = null!;
        error = string.Empty;

        if (hasCardExpiry)
        {
            error = "A card expiry is not supported for student loans.";
            return false;
        }

        if (!hasAccountNumber && !hasBillingAddress)
        {
            error = "Provide an account number or a billing address for a student loan.";
            return false;
        }

        var result = new Dictionary<string, object>();

        if (hasAccountNumber)
        {
            result["accountNumber"] = input.AccountNumber!.Trim();
        }

        if (hasBillingAddress)
        {
            if (!TryBuildAddress(input.BillingAddress!, out var address, out error))
            {
                return false;
            }
            result["creditor"] = new Dictionary<string, object> { ["billingAddress"] = address };
        }

        body = result;
        return true;
    }

    private static bool TryBuildLoan(DebtType type, DebtDetailsInput input, bool hasAccountNumber,
        bool hasBillingAddress, bool hasCardExpiry, out object body, out string error)
    {
        body = null!;
        error = string.Empty;

        if (hasBillingAddress)
        {
            error = $"A billing address is not supported for {type.ToApiName()} debts.";
            return false;
        }
        if (hasCardExpiry)
        {
            error = $"A card expiry is not supported for {type.ToApiName()} debts.";
            return false;
        }
        if (!hasAccountNumber)
        {
            error = $"Provide an account number for a {type.ToApiName()} debt.";
            return false;
        }

        body = new Dictionary<string, object>
        {
            ["liabilityProfile"] = new Dictionary<string, object> { ["accountNumber"] = input.AccountNumber!.Trim() }
        };
        return true;
    }

    private static bool TryBuildAddress(BillingAddressInput input, out Dictionary<string, object> address, out string error)
    {
        address = new Dictionary<string, object>();
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(input.Line1))
        {
            error = "A billing address requires line1.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(input.City))
        {
            error = "A billing address requires a city.";
            return false;
        }
        var state = input.State?.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(state) || !States.Contains(state))
        {
            error = "A billing address requires a valid two-letter US state.";
            return false;
        }
        var zip = input.Zip?.Trim();
        if (string.IsNullOrWhiteSpace(zip) || !ZipPattern.IsMatch(zip))
        {
            error = "A billing address requires a five-digit ZIP code.";
            return false;
        }

        address["addressLine1"] = input.Line1!.Trim();
        if (!string.IsNullOrWhiteSpace(input.Line2))
        {
            address["addressLine2"] = input.Line2!.Trim();
        }
        address["city"] = input.City!.Trim();
        address["state"] = state!;
        address["zip"] = zip!;
        return true;
    }

    private static bool TryParseCardExpiry(string value, out string month, out string year)
    {
        month = string.Empty;
        year = string.Empty;
        var match = CardExpiryPattern.Match(value.Trim());
        if (!match.Success)
        {
            return false;
        }
        month = match.Groups[1].Value;
        year = match.Groups[2].Value;
        return true;
    }
}
