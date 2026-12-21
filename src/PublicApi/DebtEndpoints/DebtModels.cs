using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>The kinds of debt Spinwheel holds, one per liability list on a Spinwheel user.</summary>
public enum DebtKind
{
    CreditCard,
    StudentLoan,
    AutoLoan,
    HomeLoan,
    PersonalLoan,
    Other,
}

public static class DebtKindNames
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
}

/// <summary>Names of the account details, as the API takes them in feature 2 and reports them in <c>missing</c>.</summary>
public static class DetailNames
{
    public const string AccountNumber = "accountNumber";
    public const string BillingAddress = "billingAddress";
    public const string CardExpiry = "cardExpiry";
}

/// <summary>One debt as the shopper sees it.</summary>
public class DebtDto
{
    public string DebtId { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    /// <summary>Outstanding balance in dollars; null when Spinwheel reports none.</summary>
    public decimal? Balance { get; set; }
    public bool CanBePaid { get; set; }
    public List<string> Missing { get; set; } = new();
}

/// <summary>Account details a shopper can give for a debt. Any of the three may be set.</summary>
public class DebtDetailsDto
{
    public string? AccountNumber { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }
    /// <summary>Card expiry as <c>MM/YYYY</c>.</summary>
    public string? CardExpiry { get; set; }
}

public class BillingAddressDto
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    /// <summary>Two-letter US state code.</summary>
    public string? State { get; set; }
    /// <summary>Five-digit ZIP code, optionally followed by <c>-</c> and the four-digit extension.</summary>
    public string? Zip { get; set; }
}

/// <summary>The outcome for one debt sent to <c>POST /api/debts/payable</c>.</summary>
public class PayableDebtResultDto
{
    public string DebtId { get; set; } = string.Empty;
    public bool Saved { get; set; }
    public string? Reason { get; set; }
    public bool CanBePaid { get; set; }
}

/// <summary>The body of every 4xx answer from the debt endpoints.</summary>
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

/// <summary>A request the debt manager cannot carry out, with the 4xx status and reason to answer with.</summary>
public sealed class DebtManagerException : Exception
{
    public DebtManagerException(int statusCode, string reason) : base(reason)
    {
        StatusCode = statusCode;
        Reason = reason;
    }

    public int StatusCode { get; }
    public string Reason { get; }
}
