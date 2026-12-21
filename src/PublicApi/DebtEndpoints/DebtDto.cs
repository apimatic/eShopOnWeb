using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.PublicApi.DebtManager;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>One of the shopper's debts.</summary>
public class DebtDto
{
    public string DebtId { get; set; } = string.Empty;

    /// <summary>creditCard, studentLoan, autoLoan, homeLoan, personalLoan or other.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Balance in dollars; null when Spinwheel reports none.</summary>
    public decimal? Balance { get; set; }

    public bool CanBePaid { get; set; }

    /// <summary>Account details Spinwheel still needs before the debt can be paid (accountNumber, billingAddress, cardExpiry).</summary>
    public List<string> Missing { get; set; } = new();

    public static DebtDto From(DebtView debt) => new()
    {
        DebtId = debt.DebtId,
        Type = debt.Kind.ToApiName(),
        Balance = debt.Balance,
        CanBePaid = debt.CanBePaid,
        Missing = debt.Missing.ToList(),
    };
}
