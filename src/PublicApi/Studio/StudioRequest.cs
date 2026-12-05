using System.Security.Claims;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Carries the JWT identity and the request's cancellation into an endpoint handler.</summary>
public class StudioRequest : BaseRequest
{
    public string? User { get; init; }
    public CancellationToken Cancellation { get; init; }

    public static string? UserName(ClaimsPrincipal principal) =>
        principal.FindFirstValue(ClaimTypes.Name) ?? principal.Identity?.Name;
}

public class StudioListClassesRequest : StudioRequest
{
    public System.DateOnly? From { get; init; }
    public System.DateOnly? To { get; init; }
}

public class StudioListSlotsRequest : StudioRequest
{
    public int SessionTypeId { get; init; }
    public System.DateOnly From { get; init; }
    public System.DateOnly To { get; init; }
}

public class StudioBookClassRequest : StudioRequest
{
    public ClassBookingRequest Body { get; init; } = new();
}

public class StudioBookAppointmentRequest : StudioRequest
{
    public AppointmentBookingRequest Body { get; init; } = new();
}

public class StudioCancelRequest : StudioRequest
{
    public long BookingId { get; init; }
}

public class StudioAdminBookClassRequest : StudioRequest
{
    public AdminClassBookingRequest Body { get; init; } = new();
}
