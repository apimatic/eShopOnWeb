using System.Collections.Generic;
using SpinwheelApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.DebtManager;

/// <summary>The debt types the shopper app shows; each maps to one Spinwheel liability array.</summary>
public enum DebtKind
{
    CreditCard,
    StudentLoan,
    AutoLoan,
    HomeLoan,
    PersonalLoan,
    Other,
}

/// <summary>The names the shopper app uses for account details (feature 2 field names).</summary>
public static class DetailNames
{
    public const string AccountNumber = "accountNumber";
    public const string BillingAddress = "billingAddress";
    public const string CardExpiry = "cardExpiry";
}

public static class DebtKindExtensions
{
    public static string ToApiName(this DebtKind kind) => kind switch
    {
        DebtKind.CreditCard => "creditCard",
        DebtKind.StudentLoan => "studentLoan",
        DebtKind.AutoLoan => "autoLoan",
        DebtKind.HomeLoan => "homeLoan",
        DebtKind.PersonalLoan => "personalLoan",
        _ => "other",
    };

    /// <summary>The account details Spinwheel accepts for this kind of debt.</summary>
    public static IReadOnlyCollection<string> AcceptedDetails(this DebtKind kind) => kind switch
    {
        DebtKind.CreditCard => [DetailNames.AccountNumber, DetailNames.CardExpiry],
        DebtKind.StudentLoan => [DetailNames.AccountNumber, DetailNames.BillingAddress],
        _ => [DetailNames.AccountNumber],
    };
}

/// <summary>One of the shopper's debts as read from Spinwheel.</summary>
public sealed record DebtView(
    string DebtId,
    DebtKind Kind,
    decimal? Balance,
    bool CanBePaid,
    IReadOnlyList<string> Missing,
    bool BalanceRefreshSupported,
    bool BalanceRecentlyRefreshed,
    string? AccountNumberLastFour,
    string? BillingLine1,
    string? BillingZip);

/// <summary>A card expiry split into the month and year Spinwheel takes.</summary>
public sealed record CardExpiry(string Month, string Year);

/// <summary>A validated billing address.</summary>
public sealed record BillingAddressDetails(string Line1, string? Line2, string City, State State, string Zip,
    string? ZipExtension);

/// <summary>Validated account details for one debt. At least one member is set.</summary>
public sealed record DebtDetails(string? AccountNumber, BillingAddressDetails? BillingAddress, CardExpiry? CardExpiry)
{
    public IEnumerable<string> FieldNames()
    {
        if (AccountNumber is not null) yield return DetailNames.AccountNumber;
        if (BillingAddress is not null) yield return DetailNames.BillingAddress;
        if (CardExpiry is not null) yield return DetailNames.CardExpiry;
    }
}
