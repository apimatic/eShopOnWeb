using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class LinkRequestBody
{
    public string? UserId { get; set; }
}

public class BillingAddressDto
{
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Zip { get; set; }
}

public class DebtDetailsDto
{
    public string? AccountNumber { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }
    public string? CardExpiry { get; set; }

    public bool IsEmpty => string.IsNullOrWhiteSpace(AccountNumber) && BillingAddress is null && string.IsNullOrWhiteSpace(CardExpiry);
}

public class PayableDebtDto : DebtDetailsDto
{
    public string? DebtId { get; set; }
}

public class DebtDto
{
    public string DebtId { get; set; } = "";
    public string Type { get; set; } = "";
    public double Balance { get; set; }
    public bool CanBePaid { get; set; }
    public List<string> Missing { get; set; } = new();
}

public class PayableResultDto
{
    public string? DebtId { get; set; }
    public bool Saved { get; set; }
    public string? Reason { get; set; }
    public bool CanBePaid { get; set; }
}

/// <summary>A failure the endpoint answers with a status and a reason.</summary>
public class DebtApiException : Exception
{
    public int Status { get; }

    public DebtApiException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}
