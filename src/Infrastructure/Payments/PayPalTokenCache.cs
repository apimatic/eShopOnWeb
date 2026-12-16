using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalTokenCache
{
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public string? AccessToken { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public string? CacheKey { get; set; }
}
