using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A durable write-ahead guard: once reserved, a create is never repeated merely
// because its outcome is unknown. The subscription itself remains in Maxio.
public class SubscriptionEnrollment
{
    [Key, MaxLength(64)]
    public string Id { get; set; } = null!;
    [Required, MaxLength(64)]
    public string Reference { get; set; } = null!;
    public bool Rejected { get; set; }
}

