using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// A debt as presented to the shopper (features 1 and 4).
/// </summary>
public class DebtDto
{
    public string DebtId { get; set; } = string.Empty;

    /// <summary>One of creditCard, studentLoan, autoLoan, homeLoan, personalLoan or other.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Outstanding balance in dollars.</summary>
    public decimal Balance { get; set; }

    /// <summary>Whether Spinwheel reports the debt as payable right now.</summary>
    public bool CanBePaid { get; set; }

    /// <summary>
    /// The account details Spinwheel still needs before the debt can be paid, named as feature 2
    /// names them (accountNumber, billingAddress, cardExpiry). Empty when nothing is missing.
    /// </summary>
    public List<string> Missing { get; set; } = new();
}

/// <summary>A billing address, as accepted by feature 2.</summary>
public class BillingAddressInput
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Zip { get; set; }

    public bool HasAny =>
        !string.IsNullOrWhiteSpace(Line1) || !string.IsNullOrWhiteSpace(Line2) ||
        !string.IsNullOrWhiteSpace(City) || !string.IsNullOrWhiteSpace(State) ||
        !string.IsNullOrWhiteSpace(Zip);
}

/// <summary>
/// The account details a shopper can supply for a debt (features 2 and 3).
/// </summary>
public class AccountDetailsInput
{
    public string? AccountNumber { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    /// <summary>Card expiry as MM/YYYY.</summary>
    public string? CardExpiry { get; set; }

    public bool HasAny =>
        !string.IsNullOrWhiteSpace(AccountNumber) ||
        (BillingAddress?.HasAny ?? false) ||
        !string.IsNullOrWhiteSpace(CardExpiry);
}

/// <summary>
/// A liability resolved from Spinwheel's user profile, in the debt manager's own terms.
/// </summary>
internal class ResolvedLiability
{
    public string DebtId { get; init; } = string.Empty;
    public DebtKind Kind { get; init; }
    public decimal Balance { get; init; }
    public bool CanBePaid { get; init; }
    public List<string> Missing { get; init; } = new();
    public bool SupportsRefresh { get; init; }

    public DebtDto ToDto() => new()
    {
        DebtId = DebtId,
        Type = Kind.ToApiName(),
        Balance = Balance,
        CanBePaid = CanBePaid,
        Missing = Missing
    };
}
