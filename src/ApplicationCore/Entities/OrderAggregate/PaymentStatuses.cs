namespace Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

/// <summary>
/// The provider's own status values that the order flow branches on. Statuses are stored exactly as
/// the provider reports them (so values this list does not name are still kept and shown).
/// </summary>
public static class PaymentStatuses
{
    public static class Authorization
    {
        public const string Created = "CREATED";
        public const string Captured = "CAPTURED";
        public const string Denied = "DENIED";
        public const string PartiallyCaptured = "PARTIALLY_CAPTURED";
        public const string Voided = "VOIDED";
        public const string Pending = "PENDING";
        public const string Expired = "EXPIRED";
    }

    public static class Capture
    {
        public const string Completed = "COMPLETED";
        public const string Declined = "DECLINED";
        public const string PartiallyRefunded = "PARTIALLY_REFUNDED";
        public const string Pending = "PENDING";
        public const string Refunded = "REFUNDED";
        public const string Failed = "FAILED";
    }

    public static class Refund
    {
        public const string Cancelled = "CANCELLED";
        public const string Failed = "FAILED";
        public const string Pending = "PENDING";
        public const string Completed = "COMPLETED";
    }
}
