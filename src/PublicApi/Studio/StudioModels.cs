using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Details the studio asks of every new client; required with a shopper's first booking.</summary>
public class FirstBookingDetails
{
    public int? HomeLocationId { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    /// <summary>yyyy-MM-dd</summary>
    public string? DateOfBirth { get; set; }
    public string? MobilePhone { get; set; }
    /// <summary>How the shopper heard of the studio; one of the studio's referral types.</summary>
    public string? ReferredBy { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}

public class ClassBookingRequest : FirstBookingDetails
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequest : FirstBookingDetails
{
    public int? SessionTypeId { get; set; }
    /// <summary>ISO-8601 date-time with its UTC offset, one of the times returned by /api/studio/slots.</summary>
    public string? StartTime { get; set; }
    public int? LocationId { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest
{
    /// <summary>The shopper's eShop user name.</summary>
    public string? ShopperUserName { get; set; }
    public int? ClassId { get; set; }
}

public static class StudioJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string Serialize(object value) => JsonSerializer.Serialize(value, Options);
}
