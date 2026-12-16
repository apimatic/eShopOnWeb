using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a write is sent to Maxio, so that the same request
/// arriving twice is not sent to the billing provider twice.
/// </summary>
public class MaxioRequestClaim
{
    [Key]
    public string ClaimKey { get; set; } = string.Empty;

    public string Operation { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public string? Result { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
