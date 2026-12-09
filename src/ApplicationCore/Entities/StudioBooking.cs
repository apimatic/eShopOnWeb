namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A studio booking made through eShop, remembered so that a repeated cancel (the mobile app resends when
/// it gets no answer) can be told apart from a booking that never belonged to the caller.
/// </summary>
public class StudioBooking
{
    public const string CLASS = "class";
    public const string APPOINTMENT = "appointment";

    public string OwnerBuyerId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public long BookingId { get; set; }
    public System.DateTimeOffset CreatedUtc { get; set; }
}
