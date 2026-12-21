using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

public enum DebtKind
{
    CreditCard,
    StudentLoan,
    AutoLoan,
    HomeLoan,
    PersonalLoan,
    Other
}

public static class DebtKinds
{
    public record Info(DebtKind Kind, string ListKey, string IdKey, string ApiType);

    public static readonly IReadOnlyList<Info> All = new[]
    {
        new Info(DebtKind.CreditCard, "creditCards", "creditCardId", "creditCard"),
        new Info(DebtKind.StudentLoan, "studentLoans", "studentLoanId", "studentLoan"),
        new Info(DebtKind.AutoLoan, "autoLoans", "autoLoanId", "autoLoan"),
        new Info(DebtKind.HomeLoan, "homeLoans", "homeLoanId", "homeLoan"),
        new Info(DebtKind.PersonalLoan, "personalLoans", "personalLoanId", "personalLoan"),
        new Info(DebtKind.Other, "miscellaneousLiabilities", "miscellaneousLiabilityId", "other"),
    };
}

/// <summary>A debt as Spinwheel reports it.</summary>
public class Debt
{
    public string DebtId { get; init; } = "";
    public DebtKind Kind { get; init; }
    public string Type { get; init; } = "other";
    public decimal Balance { get; init; }
    public bool CanBePaid { get; init; }
    public List<string> Missing { get; init; } = new();
    public bool SupportsBalanceRefresh { get; init; }
}

public class DebtDetails
{
    public string? AccountNumber { get; set; }
    public DebtAddress? BillingAddress { get; set; }
    public string? CardExpiry { get; set; }
}

public class DebtAddress
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Zip { get; set; }
}
