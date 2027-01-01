using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Short in-flight guard for a subscribe write: one row per user while a subscribe is running.
/// The primary key (UserId) makes a concurrent twin fail to insert; the row is deleted when the
/// write settles and ignored once older than its expiry. It is never sent to Maxio and never
/// answers a later request.
/// </summary>
public class SubscribeLease
{
    public string UserId { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }
}
