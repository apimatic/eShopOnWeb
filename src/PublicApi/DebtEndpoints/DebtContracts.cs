using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>A billing address as supplied by the shopper.</summary>
public class BillingAddressDto
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Zip { get; set; }

    public BillingAddressInput ToInput() => new()
    {
        Line1 = Line1,
        Line2 = Line2,
        City = City,
        State = State,
        Zip = Zip
    };
}

/// <summary>Account details a shopper enters for a debt (feature 2 and feature 3).</summary>
public class DebtDetailsFields
{
    public string? AccountNumber { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    /// <summary>Card expiry in MM/YYYY form.</summary>
    public string? CardExpiry { get; set; }

    public DebtDetailsInput ToInput() => new()
    {
        AccountNumber = AccountNumber,
        BillingAddress = BillingAddress?.ToInput(),
        CardExpiry = CardExpiry
    };
}

/// <summary>PUT /api/debts/link request.</summary>
public class LinkUserRequest
{
    public string? UserId { get; set; }
}

public class LinkUserResponse
{
    public string UserId { get; set; } = string.Empty;
    public bool Linked { get; set; }
}

/// <summary>A single debt in the shopper's list (feature 1).</summary>
public class DebtDto
{
    public string DebtId { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public decimal Balance { get; set; }
    public bool CanBePaid { get; set; }
    public List<string> Missing { get; set; } = new();

    public static DebtDto From(SpinwheelDebt debt) => new()
    {
        DebtId = debt.DebtId,
        Type = debt.Type.ToApiName(),
        Balance = debt.Balance,
        CanBePaid = debt.CanBePaid,
        Missing = debt.Missing.ToList()
    };
}

public class ListDebtsResponse
{
    public List<DebtDto> Debts { get; set; } = new();
}

/// <summary>PUT /api/debts/{debtId}/details request body (feature 2).</summary>
public class SaveDebtDetailsRequest : DebtDetailsFields
{
}

public class SaveDebtDetailsResponse
{
    public string DebtId { get; set; } = string.Empty;
    public bool Saved { get; set; }
}

/// <summary>One debt in the POST /api/debts/payable request (feature 3).</summary>
public class PayableDebtRequest : DebtDetailsFields
{
    public string? DebtId { get; set; }
}

public class MakeDebtsPayableRequest
{
    public List<PayableDebtRequest> Debts { get; set; } = new();
}

/// <summary>The outcome for one debt in the payable response (feature 3).</summary>
public class PayableDebtResult
{
    public string DebtId { get; set; } = string.Empty;
    public bool Saved { get; set; }
    public string? Reason { get; set; }
    public bool CanBePaid { get; set; }
}

public class MakeDebtsPayableResponse
{
    public List<PayableDebtResult> Debts { get; set; } = new();
}
