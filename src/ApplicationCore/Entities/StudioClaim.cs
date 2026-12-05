using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim on a studio write (create client, book, cancel). The primary key is the refusal that
/// stops a second identical request from reaching Mindbody; the result is recorded here once settled.
/// </summary>
public class StudioClaim
{
    public const string Pending = "Pending";
    public const string Unknown = "Unknown";
    public const string Settled = "Settled";

    public string Key { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string ClientKey { get; set; } = string.Empty;
    public string Status { get; set; } = Pending;
    public string? Result { get; set; }
    public string? Data { get; set; }
    public DateTime ClaimedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
