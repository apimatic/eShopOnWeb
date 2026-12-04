using System;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// An in-flight claim on a Maxio write. The composite primary key (Kind, Key) is what refuses
/// a second concurrent caller; ExpiresAt lets a crashed request's claim be taken over.
/// </summary>
[PrimaryKey(nameof(Kind), nameof(Key))]
public class MaxioClaim
{
    public string Kind { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
