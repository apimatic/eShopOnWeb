using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Account details for one debt after checking and normalising what the shopper sent,
/// and their translation into the body of Spinwheel's update endpoint for the debt's kind.
/// </summary>
public sealed partial class DebtDetails
{
    private static readonly HashSet<string> UsStates = new()
    {
        "AL", "AK", "AZ", "AR", "CA", "CO", "CT", "DC", "DE", "FL", "GA", "HI", "ID", "IL", "IN", "IA", "KS", "KY",
        "LA", "ME", "MD", "MA", "MI", "MN", "MS", "MO", "MT", "NE", "NV", "NH", "NJ", "NM", "NY", "NC", "ND", "OH",
        "OK", "OR", "PA", "RI", "SC", "SD", "TN", "TX", "UT", "VT", "VA", "WA", "WV", "WI", "WY"
    };

    private DebtDetails() { }

    public string? AccountNumber { get; private init; }
    public string? AddressLine1 { get; private init; }
    public string? AddressLine2 { get; private init; }
    public string? City { get; private init; }
    public string? State { get; private init; }
    public string? Zip { get; private init; }
    public string? ZipExtension { get; private init; }
    public string? ExpiryMonth { get; private init; }
    public string? ExpiryYear { get; private init; }

    public bool HasAccountNumber => AccountNumber != null;
    public bool HasBillingAddress => AddressLine1 != null;
    public bool HasCardExpiry => ExpiryMonth != null;

    /// <summary>Checks the format of what the shopper sent. Returns null and the reason when it is not usable.</summary>
    public static (DebtDetails? Details, string? Error) Parse(DebtDetailsDto? dto)
    {
        if (dto == null || (dto.AccountNumber == null && dto.BillingAddress == null && dto.CardExpiry == null))
        {
            return (null, "Give at least one of accountNumber, billingAddress or cardExpiry.");
        }

        string? accountNumber = null;
        if (dto.AccountNumber != null)
        {
            accountNumber = SeparatorsRegex().Replace(dto.AccountNumber, string.Empty);
            if (accountNumber.Length == 0)
                return (null, "accountNumber is empty.");
            if (accountNumber.Length > 50 || !AccountNumberRegex().IsMatch(accountNumber))
                return (null, "accountNumber must be up to 50 letters and digits.");
        }

        string? month = null, year = null;
        if (dto.CardExpiry != null)
        {
            var match = CardExpiryRegex().Match(dto.CardExpiry.Trim());
            if (!match.Success)
                return (null, "cardExpiry must be MM/YYYY, for example 03/2028.");
            month = match.Groups["month"].Value;
            year = match.Groups["year"].Value;
        }

        string? line1 = null, line2 = null, city = null, state = null, zip = null, zipExtension = null;
        if (dto.BillingAddress != null)
        {
            var address = dto.BillingAddress;
            line1 = Clean(address.Line1);
            line2 = Clean(address.Line2);
            city = Clean(address.City);
            state = Clean(address.State)?.ToUpperInvariant();
            var rawZip = Clean(address.Zip);

            if (line1 == null || city == null || state == null || rawZip == null)
                return (null, "billingAddress needs line1, city, state and zip.");
            if (line1.Length > 50 || (line2?.Length ?? 0) > 50 || city.Length > 50)
                return (null, "billingAddress line1, line2 and city can be at most 50 characters each.");
            if (!UsStates.Contains(state))
                return (null, "billingAddress state must be a two-letter US state code, for example CA.");

            var zipMatch = ZipRegex().Match(rawZip);
            if (!zipMatch.Success)
                return (null, "billingAddress zip must be 5 digits, optionally followed by -1234.");
            zip = zipMatch.Groups["zip"].Value;
            zipExtension = zipMatch.Groups["ext"].Success ? zipMatch.Groups["ext"].Value : null;
        }

        return (new DebtDetails
        {
            AccountNumber = accountNumber,
            AddressLine1 = line1,
            AddressLine2 = line2,
            City = city,
            State = state,
            Zip = zip,
            ZipExtension = zipExtension,
            ExpiryMonth = month,
            ExpiryYear = year
        }, null);
    }

    /// <summary>Checks that Spinwheel takes these details for this kind of debt. Returns the reason when it does not.</summary>
    public string? CheckAcceptedBy(DebtKind kind)
    {
        var unsupported = new List<string>();
        if (HasAccountNumber && !kind.AcceptsAccountNumber) unsupported.Add(DebtDetailNames.AccountNumber);
        if (HasBillingAddress && !kind.AcceptsBillingAddress) unsupported.Add(DebtDetailNames.BillingAddress);
        if (HasCardExpiry && !kind.AcceptsCardExpiry) unsupported.Add(DebtDetailNames.CardExpiry);

        if (unsupported.Count > 0)
        {
            return $"Spinwheel does not take {string.Join(" or ", unsupported)} for a {kind.Type} debt; " +
                   $"it takes {string.Join(" and ", kind.AcceptedDetails())}.";
        }

        if (kind == DebtKind.CreditCard && HasAccountNumber && !AccountNumber!.All(char.IsAsciiDigit))
        {
            return "A credit card accountNumber must be the full card number, digits only.";
        }

        return null;
    }

    /// <summary>The body for Spinwheel's PATCH endpoint of this kind of debt.</summary>
    public JsonObject ToSpinwheelBody(DebtKind kind)
    {
        if (kind == DebtKind.CreditCard)
        {
            var cardProfile = new JsonObject();
            if (HasAccountNumber) cardProfile["accountNumber"] = AccountNumber;
            if (HasCardExpiry) cardProfile["expirationDate"] = new JsonObject { ["month"] = ExpiryMonth, ["year"] = ExpiryYear };
            return new JsonObject { ["cardProfile"] = cardProfile };
        }

        if (kind == DebtKind.StudentLoan)
        {
            var body = new JsonObject();
            if (HasAccountNumber) body["accountNumber"] = AccountNumber;
            if (HasBillingAddress)
            {
                var address = new JsonObject { ["addressLine1"] = AddressLine1 };
                if (AddressLine2 != null) address["addressLine2"] = AddressLine2;
                address["city"] = City;
                address["state"] = State;
                address["zip"] = Zip;
                if (ZipExtension != null) address["zipExtension"] = ZipExtension;
                body["creditor"] = new JsonObject { ["billingAddress"] = address };
            }
            return body;
        }

        return new JsonObject { ["liabilityProfile"] = new JsonObject { ["accountNumber"] = AccountNumber } };
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex(@"[\s-]")]
    private static partial Regex SeparatorsRegex();

    [GeneratedRegex(@"^[A-Za-z0-9]+$")]
    private static partial Regex AccountNumberRegex();

    [GeneratedRegex(@"^(?<month>0[1-9]|1[0-2])/(?<year>\d{4})$")]
    private static partial Regex CardExpiryRegex();

    [GeneratedRegex(@"^(?<zip>\d{5})(-(?<ext>\d{4}))?$")]
    private static partial Regex ZipRegex();
}
