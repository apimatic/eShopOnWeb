using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>One of the shopper's debts as Spinwheel holds it.</summary>
public sealed class DebtDto
{
    public string DebtId { get; set; } = string.Empty;

    /// <summary><c>creditCard</c>, <c>studentLoan</c>, <c>autoLoan</c>, <c>homeLoan</c>, <c>personalLoan</c> or <c>other</c>.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Outstanding balance in dollars; null when Spinwheel reports none.</summary>
    public decimal? Balance { get; set; }

    public bool CanBePaid { get; set; }

    /// <summary>Account details Spinwheel still needs before the debt can be paid (<c>accountNumber</c>, <c>billingAddress</c>, <c>cardExpiry</c>).</summary>
    public IReadOnlyList<string> Missing { get; set; } = new List<string>();
}

public sealed class BillingAddressDto
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Zip { get; set; }
}

/// <summary>The account details a shopper can save for a debt; any subset may be sent.</summary>
public class DebtDetailsDto
{
    public string? AccountNumber { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    /// <summary>Card expiry as <c>MM/YYYY</c>.</summary>
    public string? CardExpiry { get; set; }
}

public static class DebtTypes
{
    public const string CreditCard = "creditCard";
    public const string StudentLoan = "studentLoan";
    public const string AutoLoan = "autoLoan";
    public const string HomeLoan = "homeLoan";
    public const string PersonalLoan = "personalLoan";
    public const string Other = "other";
}

public static class DetailNames
{
    public const string AccountNumber = "accountNumber";
    public const string BillingAddress = "billingAddress";
    public const string CardExpiry = "cardExpiry";
}
