using System;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

/// <summary>
/// A Maxio customer. The integration keys customers by their unique
/// <see cref="Reference"/> ("eshop:{username}"), which makes customer
/// creation idempotent across eShopOnWeb users and app restarts.
/// </summary>
public class MaxioCustomer
{
    public int Id { get; set; }

    public string? FirstName { get; set; }

    public string? LastName { get; set; }

    public string? Email { get; set; }

    public string? Reference { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }
}

/// <summary>
/// Payload for POST /customers.json.
/// </summary>
public class MaxioCustomerRequest
{
    public string? FirstName { get; set; }

    public string? LastName { get; set; }

    public string? Email { get; set; }

    public string? Reference { get; set; }
}