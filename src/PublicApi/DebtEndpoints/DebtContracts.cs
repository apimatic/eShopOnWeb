using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

// ---- Request bodies ----

/// <summary>Body of <c>PUT /api/debts/link</c>.</summary>
public class LinkDebtsRequest
{
    public string? UserId { get; set; }
}

/// <summary>A billing address as the shopper supplies it.</summary>
public class BillingAddressRequest
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Zip { get; set; }
}

/// <summary>Body of <c>PUT /api/debts/{debtId}/details</c>. Any subset may be present.</summary>
public class SaveDebtDetailsRequest
{
    public string? AccountNumber { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
    public string? CardExpiry { get; set; }
}

/// <summary>One entry in a make-payable request.</summary>
public class PayableDebtRequest
{
    public string? DebtId { get; set; }
    public string? AccountNumber { get; set; }
    public BillingAddressRequest? BillingAddress { get; set; }
    public string? CardExpiry { get; set; }
}

/// <summary>Body of <c>POST /api/debts/payable</c>.</summary>
public class MakeDebtsPayableRequest
{
    public List<PayableDebtRequest>? Debts { get; set; }
}

// ---- Response bodies ----

public class LinkDebtsResponse
{
    public bool Linked { get; set; }
}

public class DebtsResponse
{
    public List<DebtView> Debts { get; set; } = new();
}

public class SaveDebtDetailsResponse
{
    public string DebtId { get; set; } = string.Empty;
    public bool Saved { get; set; }
}

public class MakeDebtsPayableResponse
{
    public List<PayableResultItem> Debts { get; set; } = new();
}

public class DebtErrorResponse
{
    public string Reason { get; set; } = string.Empty;
}
