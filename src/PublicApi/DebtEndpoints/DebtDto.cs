using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>One of the shopper's debts, as Spinwheel holds it.</summary>
public class DebtDto
{
    public string DebtId { get; set; } = string.Empty;

    /// <summary>creditCard, studentLoan, autoLoan, homeLoan, personalLoan or other.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Outstanding balance in dollars; null when Spinwheel has no balance for the debt.</summary>
    public decimal? Balance { get; set; }

    public bool CanBePaid { get; set; }

    /// <summary>Account details Spinwheel still needs before the debt can be paid: accountNumber, billingAddress, cardExpiry.</summary>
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

/// <summary>Account details a shopper can give for a debt; any of them may be left out.</summary>
public class DebtDetailsDto
{
    public string? AccountNumber { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    /// <summary>MM/YYYY</summary>
    public string? CardExpiry { get; set; }
}

/// <summary>Why the debt manager could not carry out a request.</summary>
public class DebtErrorResponse
{
    public int StatusCode { get; set; }
    public string Reason { get; set; } = string.Empty;

    /// <summary>Same as <see cref="Reason"/>, matching the ErrorDetails shape used elsewhere in the API.</summary>
    public string Message { get; set; } = string.Empty;
}
