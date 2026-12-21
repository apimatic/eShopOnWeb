using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>A single debt the shopper holds in Spinwheel.</summary>
public class DebtDto
{
    public string DebtId { get; set; } = string.Empty;

    /// <summary>One of: creditCard, studentLoan, autoLoan, homeLoan, personalLoan, other.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Outstanding balance in dollars, or null when Spinwheel reports no balance for the debt.</summary>
    public double? Balance { get; set; }

    public bool CanBePaid { get; set; }

    /// <summary>
    /// Account details the debt still needs before it can be paid, by the names the save-details feature
    /// uses (accountNumber, billingAddress, cardExpiry). Empty when the debt needs nothing.
    /// </summary>
    public List<string> Missing { get; set; } = new();
}

/// <summary>Response for GET /api/debts and POST /api/debts/refresh.</summary>
public class DebtsResponse
{
    public List<DebtDto> Debts { get; set; } = new();
}

/// <summary>A US billing address the shopper enters for a debt.</summary>
public class BillingAddressDto
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Zip { get; set; }
}

/// <summary>The account details a shopper can save for a debt.</summary>
public class DebtDetailsInput
{
    public string? AccountNumber { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    /// <summary>Card expiry in MM/YYYY form.</summary>
    public string? CardExpiry { get; set; }
}

/// <summary>Body for PUT /api/debts/link.</summary>
public class LinkDebtsRequest
{
    public string? UserId { get; set; }
}

/// <summary>Body for PUT /api/debts/{debtId}/details.</summary>
public class SaveDebtDetailsRequest : DebtDetailsInput
{
}

/// <summary>One debt's details in POST /api/debts/payable.</summary>
public class PayableDebtInput : DebtDetailsInput
{
    public string? DebtId { get; set; }
}

/// <summary>Body for POST /api/debts/payable.</summary>
public class MakeDebtsPayableRequest
{
    public List<PayableDebtInput> Debts { get; set; } = new();
}

/// <summary>One debt's outcome in the POST /api/debts/payable response.</summary>
public class PayableDebtResult
{
    public string DebtId { get; set; } = string.Empty;
    public bool Saved { get; set; }

    /// <summary>Reason the details were not saved; null when they were.</summary>
    public string? Reason { get; set; }

    public bool CanBePaid { get; set; }
}

/// <summary>Response for POST /api/debts/payable.</summary>
public class MakeDebtsPayableResponse
{
    public List<PayableDebtResult> Debts { get; set; } = new();
}
