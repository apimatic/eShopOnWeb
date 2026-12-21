using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>The debt types the debt manager reports.</summary>
public static class DebtTypes
{
    public const string CreditCard = "creditCard";
    public const string StudentLoan = "studentLoan";
    public const string AutoLoan = "autoLoan";
    public const string HomeLoan = "homeLoan";
    public const string PersonalLoan = "personalLoan";
    public const string Other = "other";
}

/// <summary>The account details a debt can still need, by the names <see cref="DebtDetailsInput"/> uses.</summary>
public static class DebtDetailNames
{
    public const string AccountNumber = "accountNumber";
    public const string BillingAddress = "billingAddress";
    public const string CardExpiry = "cardExpiry";
}

public class DebtDto
{
    public string DebtId { get; set; } = string.Empty;
    public string Type { get; set; } = DebtTypes.Other;
    /// <summary>Outstanding balance in dollars; null when Spinwheel holds no balance for the debt.</summary>
    public decimal? Balance { get; set; }
    public bool CanBePaid { get; set; }
    public List<string> Missing { get; set; } = new();
}

/// <summary>Account details a shopper can give for one debt. Any subset may be sent.</summary>
public class DebtDetailsInput
{
    public string? AccountNumber { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }
    /// <summary>Card expiry as MM/YYYY.</summary>
    public string? CardExpiry { get; set; }
}

public class BillingAddressInput
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Zip { get; set; }
}

/// <summary>The body every debt endpoint answers with when it cannot carry out a request.</summary>
public class DebtErrorResponse
{
    public DebtErrorResponse(int statusCode, string reason)
    {
        StatusCode = statusCode;
        Reason = reason;
    }

    public int StatusCode { get; }
    public string Reason { get; }
}
