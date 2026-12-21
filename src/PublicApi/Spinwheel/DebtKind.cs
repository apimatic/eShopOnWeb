using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// The kinds of debt ("liabilities") Spinwheel holds on a user, how each appears in the
/// GET /v1/users profile, and which account details Spinwheel lets us update on it.
/// </summary>
public sealed class DebtKind
{
    private DebtKind(string type, string profileArray, string idProperty, string liabilityType,
        bool secureHost, bool acceptsAccountNumber, bool acceptsBillingAddress, bool acceptsCardExpiry)
    {
        Type = type;
        ProfileArray = profileArray;
        IdProperty = idProperty;
        LiabilityType = liabilityType;
        SecureHost = secureHost;
        AcceptsAccountNumber = acceptsAccountNumber;
        AcceptsBillingAddress = acceptsBillingAddress;
        AcceptsCardExpiry = acceptsCardExpiry;
    }

    /// <summary>The debt type the shopper app sees.</summary>
    public string Type { get; }

    /// <summary>Array in the user profile, which is also the path segment of its PATCH endpoint.</summary>
    public string ProfileArray { get; }

    public string IdProperty { get; }

    public string LiabilityType { get; }

    /// <summary>Whether the PATCH endpoint is served only from the secure host.</summary>
    public bool SecureHost { get; }

    public bool AcceptsAccountNumber { get; }
    public bool AcceptsBillingAddress { get; }
    public bool AcceptsCardExpiry { get; }

    public static readonly DebtKind CreditCard = new("creditCard", "creditCards", "creditCardId", "CREDIT_CARD",
        secureHost: true, acceptsAccountNumber: true, acceptsBillingAddress: false, acceptsCardExpiry: true);

    public static readonly DebtKind StudentLoan = new("studentLoan", "studentLoans", "studentLoanId", "STUDENT_LOAN",
        secureHost: false, acceptsAccountNumber: true, acceptsBillingAddress: true, acceptsCardExpiry: false);

    public static readonly DebtKind AutoLoan = new("autoLoan", "autoLoans", "autoLoanId", "AUTO_LOAN",
        secureHost: false, acceptsAccountNumber: true, acceptsBillingAddress: false, acceptsCardExpiry: false);

    public static readonly DebtKind HomeLoan = new("homeLoan", "homeLoans", "homeLoanId", "HOME_LOAN",
        secureHost: false, acceptsAccountNumber: true, acceptsBillingAddress: false, acceptsCardExpiry: false);

    public static readonly DebtKind PersonalLoan = new("personalLoan", "personalLoans", "personalLoanId", "PERSONAL_LOAN",
        secureHost: false, acceptsAccountNumber: true, acceptsBillingAddress: false, acceptsCardExpiry: false);

    public static readonly DebtKind Other = new("other", "miscellaneousLiabilities", "miscellaneousLiabilityId", "MISCELLANEOUS_LIABILITY",
        secureHost: false, acceptsAccountNumber: true, acceptsBillingAddress: false, acceptsCardExpiry: false);

    public static IReadOnlyList<DebtKind> All { get; } = new[] { CreditCard, StudentLoan, AutoLoan, HomeLoan, PersonalLoan, Other };

    public IEnumerable<string> AcceptedDetails()
    {
        if (AcceptsAccountNumber) yield return DebtDetailNames.AccountNumber;
        if (AcceptsBillingAddress) yield return DebtDetailNames.BillingAddress;
        if (AcceptsCardExpiry) yield return DebtDetailNames.CardExpiry;
    }

    public override string ToString() => Type;

    public static DebtKind? FromType(string type) => All.FirstOrDefault(k => k.Type == type);
}

/// <summary>Names of the account details, as the shopper app uses them.</summary>
public static class DebtDetailNames
{
    public const string AccountNumber = "accountNumber";
    public const string BillingAddress = "billingAddress";
    public const string CardExpiry = "cardExpiry";
}
