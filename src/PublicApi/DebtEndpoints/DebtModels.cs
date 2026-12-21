using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class DebtDto
{
    public string DebtId { get; set; } = "";
    public string Type { get; set; } = "other";
    public decimal? Balance { get; set; }
    public bool CanBePaid { get; set; }
    public List<string> Missing { get; set; } = new();
}

public class AddressDto
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Zip { get; set; }
}

public class DebtDetails
{
    public string? AccountNumber { get; set; }
    public AddressDto? BillingAddress { get; set; }
    /// <summary>MM/YYYY</summary>
    public string? CardExpiry { get; set; }
}

public static class DebtNames
{
    public const string AccountNumber = "accountNumber";
    public const string BillingAddress = "billingAddress";
    public const string CardExpiry = "cardExpiry";
}

public enum DebtKind { CreditCard, StudentLoan, AutoLoan, HomeLoan, PersonalLoan, Other }

/// <summary>A debt as Spinwheel reports it, reduced to what the app needs.</summary>
public class SpinwheelDebt
{
    public string Id { get; init; } = "";
    public DebtKind Kind { get; init; }
    public decimal? Balance { get; init; }
    public bool CanBePaid { get; init; }
    public List<string> Missing { get; init; } = new();
    public bool SupportsBalanceRefresh { get; init; }

    public string TypeName => Kind switch
    {
        DebtKind.CreditCard => "creditCard",
        DebtKind.StudentLoan => "studentLoan",
        DebtKind.AutoLoan => "autoLoan",
        DebtKind.HomeLoan => "homeLoan",
        DebtKind.PersonalLoan => "personalLoan",
        _ => "other"
    };

    public DebtDto ToDto() => new()
    {
        DebtId = Id,
        Type = TypeName,
        Balance = Balance,
        CanBePaid = CanBePaid,
        Missing = Missing.ToList()
    };

    private static readonly (string List, string IdKey, DebtKind Kind)[] Lists =
    {
        ("creditCards", "creditCardId", DebtKind.CreditCard),
        ("studentLoans", "studentLoanId", DebtKind.StudentLoan),
        ("autoLoans", "autoLoanId", DebtKind.AutoLoan),
        ("homeLoans", "homeLoanId", DebtKind.HomeLoan),
        ("personalLoans", "personalLoanId", DebtKind.PersonalLoan),
        ("miscellaneousLiabilities", "miscellaneousLiabilityId", DebtKind.Other),
    };

    /// <summary>Reads the debts out of a "Retrieve a User" response.</summary>
    public static List<SpinwheelDebt> ParseUser(JsonNode response)
    {
        var data = response["data"];
        var result = new List<SpinwheelDebt>();
        foreach (var (list, idKey, kind) in Lists)
        {
            if (data?[list] is not JsonArray items) continue;
            foreach (var item in items)
            {
                var id = Str(item?[idKey]);
                if (item == null || string.IsNullOrEmpty(id)) continue;

                var bill = item["capabilities"]?["payments"]?["billPayment"];
                var realtime = item["capabilities"]?["data"]?["realtimeBalance"];
                result.Add(new SpinwheelDebt
                {
                    Id = id,
                    Kind = kind,
                    Balance = Num(item["balanceDetails"]?["outstandingBalance"]),
                    CanBePaid = Str(bill?["availability"]) == "SUPPORTED",
                    Missing = MissingFrom(bill),
                    // Only credit cards can be refreshed through the liabilities refresh API.
                    SupportsBalanceRefresh = kind == DebtKind.CreditCard && Str(realtime?["availability"]) == "SUPPORTED"
                });
            }
        }
        return result;
    }

    /// <summary>The details Spinwheel says the bill payment still needs, by the names the details endpoint uses.</summary>
    private static List<string> MissingFrom(JsonNode? billPayment)
    {
        var missing = new List<string>();
        if (billPayment?["fieldErrors"] is not JsonArray errors) return missing;
        foreach (var e in errors)
        {
            var field = (Str(e?["field"]) ?? "").ToUpperInvariant();
            string? name =
                field.Contains("EXPIR") ? DebtNames.CardExpiry :
                field.Contains("ADDRESS") ? DebtNames.BillingAddress :
                field.Contains("NUMBER") ? DebtNames.AccountNumber : null;
            if (name != null && !missing.Contains(name)) missing.Add(name);
        }
        return missing;
    }

    private static string? Str(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static decimal? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<decimal>(out var d)) return d;
        if (v.TryGetValue<double>(out var f)) return (decimal)f;
        return null;
    }
}

/// <summary>Validation of the details a shopper enters, and their translation to Spinwheel's update bodies.</summary>
public static class DebtDetailsMapper
{
    private static readonly Regex Digits = new("^[0-9]+$", RegexOptions.Compiled);
    private static readonly Regex Expiry = new("^(0[1-9]|1[0-2])/([0-9]{4})$", RegexOptions.Compiled);
    private static readonly Regex State = new("^[A-Za-z]{2}$", RegexOptions.Compiled);
    private static readonly Regex Zip = new("^[0-9]{5}$", RegexOptions.Compiled);

    /// <summary>Returns a reason when the details cannot be saved on a debt of this kind, else null.</summary>
    public static string? Validate(DebtKind kind, DebtDetails? d)
    {
        if (d == null || (d.AccountNumber == null && d.BillingAddress == null && d.CardExpiry == null))
            return "Give at least one of accountNumber, billingAddress or cardExpiry.";

        if (d.AccountNumber != null)
        {
            var n = d.AccountNumber;
            if (!Digits.IsMatch(n) || n.Length > 34) return "accountNumber must be digits only.";
            if (kind == DebtKind.CreditCard && n.Length < 6) return "accountNumber must have at least 6 digits.";
        }

        if (d.CardExpiry != null)
        {
            if (kind != DebtKind.CreditCard) return "cardExpiry applies to credit cards only.";
            if (!Expiry.IsMatch(d.CardExpiry)) return "cardExpiry must be MM/YYYY.";
        }

        if (d.BillingAddress != null)
        {
            if (kind != DebtKind.StudentLoan) return "billingAddress can only be saved on a student loan.";
            var a = d.BillingAddress;
            if (string.IsNullOrWhiteSpace(a.Line1) || string.IsNullOrWhiteSpace(a.City)
                || string.IsNullOrWhiteSpace(a.State) || string.IsNullOrWhiteSpace(a.Zip))
                return "billingAddress needs line1, city, state and zip.";
            if (!State.IsMatch(a.State.Trim())) return "billingAddress.state must be a two-letter state code.";
            if (!Zip.IsMatch(a.Zip.Trim())) return "billingAddress.zip must be 5 digits.";
            if (a.Line1.Length > 50 || (a.Line2?.Length ?? 0) > 50 || a.City.Length > 50)
                return "billingAddress lines and city can have at most 50 characters.";
        }
        return null;
    }

    /// <summary>The Spinwheel update call (path, host, body) for already validated details.</summary>
    public static (string Path, bool Secure, JsonNode Body) ToUpdate(string spinwheelUserId, SpinwheelDebt debt, DebtDetails d)
    {
        var u = Uri.EscapeDataString(spinwheelUserId);
        var id = Uri.EscapeDataString(debt.Id);
        switch (debt.Kind)
        {
            case DebtKind.CreditCard:
                var card = new JsonObject();
                if (d.AccountNumber != null) card["accountNumber"] = d.AccountNumber;
                if (d.CardExpiry != null)
                {
                    var parts = d.CardExpiry.Split('/');
                    card["expirationDate"] = new JsonObject { ["month"] = parts[0], ["year"] = parts[1] };
                }
                return ($"/v1/users/{u}/creditCards/{id}", true, new JsonObject { ["cardProfile"] = card });

            case DebtKind.StudentLoan:
                var body = new JsonObject();
                if (d.AccountNumber != null) body["accountNumber"] = d.AccountNumber;
                if (d.BillingAddress is { } a)
                {
                    var addr = new JsonObject
                    {
                        ["addressLine1"] = a.Line1!.Trim(),
                        ["city"] = a.City!.Trim(),
                        ["state"] = a.State!.Trim().ToUpperInvariant(),
                        ["zip"] = a.Zip!.Trim()
                    };
                    if (!string.IsNullOrWhiteSpace(a.Line2)) addr["addressLine2"] = a.Line2.Trim();
                    body["creditor"] = new JsonObject { ["billingAddress"] = addr };
                }
                return ($"/v1/users/{u}/studentLoans/{id}", false, body);

            default:
                var segment = debt.Kind switch
                {
                    DebtKind.AutoLoan => "autoLoans",
                    DebtKind.HomeLoan => "homeLoans",
                    DebtKind.PersonalLoan => "personalLoans",
                    _ => "miscellaneousLiabilities"
                };
                return ($"/v1/users/{u}/{segment}/{id}", false,
                    new JsonObject { ["liabilityProfile"] = new JsonObject { ["accountNumber"] = d.AccountNumber } });
        }
    }
}
