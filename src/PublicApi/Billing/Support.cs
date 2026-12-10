using System;
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Hooks;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out: answered with this 4xx/5xx status and reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

/// <summary>Remembers the body of the last non-2xx Maxio answer, so the reason can be relayed.</summary>
public sealed class ErrorBodyCapture
{
    public string? Body { get; set; }
    public static readonly AsyncLocal<ErrorBodyCapture?> Current = new();

    public static SdkHook Hook { get; } = SdkHook.OnResponse(async (res, _, ct) =>
    {
        var box = Current.Value;
        if (box is null || res.IsSuccessStatusCode || res.Content is null) return;
        try { box.Body = await res.Content.ReadAsStringAsync(ct); } catch { /* reason is best effort */ }
    });
}

/// <summary>
/// Callers of one key take turns inside this process; the provider's record settles the rest
/// (other instances, restarts, dropped calls). Nothing is stored that could go stale.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } done) return done;
            try { return await write(ct); }
            catch (Exception ex) when (ex is SdkConnectionException
                                       || ex is ApiException { StatusCode: >= System.Net.HttpStatusCode.BadRequest and < System.Net.HttpStatusCode.InternalServerError })
            {
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally { turn.Release(); }
    }
}

public record Shopper(string Reference, string Email, string FirstName, string LastName);

/// <summary>Derives the shopper's Maxio identity from the JWT only.</summary>
public class ShopperResolver
{
    public const string ReferencePrefix = "eshop:";
    private readonly UserManager<ApplicationUser> _users;
    public ShopperResolver(UserManager<ApplicationUser> users) => _users = users;

    public static string? NameOf(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;

    public static string ReferenceOf(ClaimsPrincipal user)
    {
        var name = NameOf(user);
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token carries no user name.");
        return ReferencePrefix + name.Trim().ToLowerInvariant();
    }

    public async Task<Shopper> ResolveAsync(ClaimsPrincipal user)
    {
        var reference = ReferenceOf(user);
        var name = NameOf(user)!.Trim();
        var email = name.Contains('@') ? name : (await _users.FindByNameAsync(name))?.Email;
        if (string.IsNullOrWhiteSpace(email))
            throw new BillingException(422, "The signed-in user has no email address, which the billing system requires.");
        var local = email.Split('@')[0];
        var first = local.Length == 0 ? "Shopper" : char.ToUpperInvariant(local[0]) + local[1..];
        return new Shopper(reference, email, first, "Shopper");
    }
}
