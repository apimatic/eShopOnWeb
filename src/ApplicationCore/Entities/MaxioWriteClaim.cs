using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on one billing write (insert-or-fail on the primary key) so identical concurrent requests
/// make one Maxio write and share its result.
/// </summary>
public class MaxioWriteClaim
{
    public string ClaimKey { get; set; } = string.Empty;
    public bool Completed { get; set; }
    public string? ResultJson { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
}
