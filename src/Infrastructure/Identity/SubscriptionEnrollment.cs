using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable reservation is made before sending the billable request. Never resend an
// unresolved reservation: a lost response does not mean that Maxio did not create it.
public class SubscriptionEnrollment
{
    public Guid Id { get; set; }
    [MaxLength(255)] public string Site { get; set; } = "";
    [MaxLength(128)] public string UserId { get; set; } = "";
    [MaxLength(128)] public string ProductHandle { get; set; } = "";
    public long? SubscriptionId { get; set; }
}
