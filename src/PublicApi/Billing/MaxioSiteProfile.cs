using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Process-lifetime cache of the Maxio site facts the integration depends on (singleton). Today: whether the
/// site runs Relationship Invoicing, which decides the valid invoice-based payment collection method.
/// Site architecture does not change at runtime, so it is read once and kept.
/// </summary>
public sealed class MaxioSiteProfile
{
    public SemaphoreSlim LoadLock { get; } = new(1, 1);

    /// <summary>Null until read successfully.</summary>
    public bool? RelationshipInvoicingEnabled { get; set; }

    public bool Loaded { get; set; }
}
