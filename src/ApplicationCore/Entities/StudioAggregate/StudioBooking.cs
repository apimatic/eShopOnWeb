using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// A class or appointment booking made through this application. The id is derived from
/// (user, kind, target), so the primary key refuses a second claim on the same booking.
/// </summary>
public class StudioBooking
{
    public const string KindClass = "Class";
    public const string KindAppointment = "Appointment";

    public const string StatusPending = "Pending";
    public const string StatusActive = "Active";
    public const string StatusCancelling = "Cancelling";
    public const string StatusCancelled = "Cancelled";
    /// <summary>The write may or may not have reached Mindbody; settled by re-reading the client's schedule.</summary>
    public const string StatusUnknown = "Unknown";

    public Guid Id { get; set; }
    public string UserKey { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string Kind { get; set; } = KindClass;
    public string TargetKey { get; set; } = string.Empty;
    public string Status { get; set; } = StatusPending;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int? ClassId { get; set; }
    public int? SessionTypeId { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
    public long? VisitId { get; set; }
    public long? AppointmentId { get; set; }
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
    public DateTime StartUtc { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Optimistic concurrency token, incremented by every write.</summary>
    public int Version { get; set; }

    public static string KeyOf(string userName) => userName.Trim().ToUpperInvariant();

    public static Guid IdFor(string userName, string kind, string targetKey)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes($"{KeyOf(userName)}|{kind}|{targetKey}"));
        return new Guid(hash);
    }
}
