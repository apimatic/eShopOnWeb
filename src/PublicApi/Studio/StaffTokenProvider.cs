using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Staff user token for the calls Mindbody only accepts with one. Cached until shortly before it expires and
/// re-issued (single flight), so a process that runs for weeks never uses an expired token.
/// </summary>
public class StaffTokenProvider
{
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);
    private readonly StudioGateway _gateway;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _authorization;
    private DateTimeOffset _expires;

    public StaffTokenProvider(StudioGateway gateway) => _gateway = gateway;

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var current = _authorization;
        if (current is not null && DateTimeOffset.UtcNow < _expires - Margin) return current;
        await _lock.WaitAsync(ct);
        try
        {
            if (_authorization is not null && DateTimeOffset.UtcNow < _expires - Margin) return _authorization;
            var (auth, expires) = await _gateway.IssueStaffTokenAsync(ct);
            _authorization = auth;
            _expires = expires;
            return auth;
        }
        finally { _lock.Release(); }
    }

    /// <summary>Drops a token Mindbody rejected (unless a newer one is already cached).</summary>
    public void Invalidate(string rejected)
    {
        if (_authorization == rejected) _authorization = null;
    }
}
