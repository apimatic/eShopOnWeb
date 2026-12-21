using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>An application failure that the endpoint answers with a 4xx/5xx status and a reason.</summary>
public class DebtException(int statusCode, string reason) : Exception(reason)
{
    public int StatusCode { get; } = statusCode;
}

public class BillingAddressDto
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Zip { get; set; }
}

public class DebtDetails
{
    public string? AccountNumber { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }
    public string? CardExpiry { get; set; }
}

public class DebtDto
{
    public string DebtId { get; set; } = "";
    public string Type { get; set; } = "other";
    public double Balance { get; set; }
    public bool CanBePaid { get; set; }
    public List<string> Missing { get; set; } = new();
}

public class DebtListResponse
{
    public List<DebtDto> Debts { get; set; } = new();
}

public enum RefreshKind { None, CreditCard, AutoLoan, StudentLoan }

/// <summary>A debt as read from Spinwheel, with what the app needs internally.</summary>
public record DebtRecord(
    DebtDto Dto,
    RefreshKind Refresh,
    bool RefreshSupported,
    bool RefreshExhausted,
    string? LiabilityGroupId,
    double UpdatedOn);

public class DebtSnapshot
{
    public required string UserId { get; init; }
    public required IReadOnlyList<DebtRecord> Debts { get; init; }
}
