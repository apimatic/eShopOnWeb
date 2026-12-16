using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public class MaxioCustomerLink
{
    public string Username { get; set; } = string.Empty;
    public int CustomerId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
