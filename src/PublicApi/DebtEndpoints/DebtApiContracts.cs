using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

// Request/response bodies for the debt manager API.

/// <summary>Body of PUT /api/debts/link.</summary>
public class LinkUserRequest
{
    /// <summary>The shopper's Spinwheel user ID.</summary>
    public string? UserId { get; set; }
}

public class LinkUserResponse
{
    public string UserId { get; set; } = string.Empty;
}

/// <summary>Response of GET /api/debts and POST /api/debts/refresh.</summary>
public class DebtsResponse
{
    public List<DebtDto> Debts { get; set; } = new();
}

/// <summary>Body of PUT /api/debts/{debtId}/details.</summary>
public class SaveDebtDetailsRequest
{
    public string? AccountNumber { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }
    public string? CardExpiry { get; set; }

    public AccountDetailsInput ToDetails() => new()
    {
        AccountNumber = AccountNumber,
        BillingAddress = BillingAddress,
        CardExpiry = CardExpiry
    };
}

public class SaveDebtDetailsResponse
{
    public string DebtId { get; set; } = string.Empty;
    public bool Saved { get; set; }
}

/// <summary>Body of POST /api/debts/payable.</summary>
public class MakeDebtsPayableRequest
{
    public List<PayableDebtInput> Debts { get; set; } = new();
}

public class PayableDebtInput
{
    public string? DebtId { get; set; }
    public string? AccountNumber { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }
    public string? CardExpiry { get; set; }

    public AccountDetailsInput ToDetails() => new()
    {
        AccountNumber = AccountNumber,
        BillingAddress = BillingAddress,
        CardExpiry = CardExpiry
    };
}

public class MakeDebtsPayableResponse
{
    public List<PayableResultDto> Debts { get; set; } = new();
}

public class PayableResultDto
{
    public string DebtId { get; set; } = string.Empty;
    public bool Saved { get; set; }
    public string? Reason { get; set; }
    public bool CanBePaid { get; set; }
}
