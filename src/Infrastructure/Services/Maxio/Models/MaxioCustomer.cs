using System;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

/// <summary>
/// Customer (spec: components/schemas/Customer.yaml).
/// The "reference" field holds the eShopOnWeb user id, which is what makes customer
/// creation idempotent (lookup-by-reference before create; references are unique).
/// </summary>
public class MaxioCustomer
{
    public long Id { get; set; }

    public string? FirstName { get; set; }

    public string? LastName { get; set; }

    public string? Email { get; set; }

    public string? Organization { get; set; }

    public string? Reference { get; set; }

    public bool? Verified { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }
}