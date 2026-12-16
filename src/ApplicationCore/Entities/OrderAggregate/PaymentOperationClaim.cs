using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

public class PaymentOperationClaim : IAggregateRoot
{
    public string Key { get; set; } = string.Empty;
    public string Operation { get; set; } = string.Empty;
    public int OrderId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public bool Completed { get; set; }
}
