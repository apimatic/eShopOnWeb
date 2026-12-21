using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>The debt kinds the shopper app shows.</summary>
public static class DebtTypes
{
    public const string CreditCard = "creditCard";
    public const string StudentLoan = "studentLoan";
    public const string AutoLoan = "autoLoan";
    public const string HomeLoan = "homeLoan";
    public const string PersonalLoan = "personalLoan";
    public const string Other = "other";
}

/// <summary>The account details a shopper can give for a debt, by the names the API uses.</summary>
public static class DebtDetailNames
{
    public const string AccountNumber = "accountNumber";
    public const string BillingAddress = "billingAddress";
    public const string CardExpiry = "cardExpiry";
}

public class DebtDto
{
    public string DebtId { get; set; } = string.Empty;

    /// <summary>creditCard, studentLoan, autoLoan, homeLoan, personalLoan or other.</summary>
    public string Type { get; set; } = DebtTypes.Other;

    /// <summary>Outstanding balance in dollars.</summary>
    public decimal Balance { get; set; }

    public bool CanBePaid { get; set; }

    /// <summary>Account details Spinwheel still needs before the debt can be paid; empty when none.</summary>
    public List<string> Missing { get; set; } = new();
}

public class BillingAddressDto
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Zip { get; set; }
}

/// <summary>Account details for one debt; any of the three may be given.</summary>
public class DebtDetailsRequest : BaseRequest
{
    public string? AccountNumber { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    /// <summary>MM/YYYY.</summary>
    public string? CardExpiry { get; set; }
}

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

/// <summary>The app cannot carry out the shopper's request; answered with <see cref="StatusCode"/> and <see cref="Reason"/>.</summary>
public class DebtManagerException : Exception
{
    public DebtManagerException(int statusCode, string reason) : base(reason)
    {
        StatusCode = statusCode;
        Reason = reason;
    }

    public int StatusCode { get; }
    public string Reason { get; }
}

public class PayableDebtResult
{
    public string DebtId { get; set; } = string.Empty;
    public bool Saved { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; set; }

    public bool CanBePaid { get; set; }
}
