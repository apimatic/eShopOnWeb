using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

/// <summary>
/// Construction helpers for the Maxio subscription tests: an SDK client over the stub
/// seam (with the placeholder credential the SDK requires even against a stub), a fresh
/// in-memory <see cref="CatalogContext"/> per test (unique database name — the provider is
/// process-wide), and a real <see cref="UserManager{TUser}"/> over an in-memory identity
/// store.
/// </summary>
internal static class MaxioTestHelpers
{
    public static MaxioSettings Settings() => new()
    {
        ApiKey = "test-api-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "eshop-subscribe",
    };

    public static MaxioAdvancedBillingClient CreateClient(FakeMaxioSite site, out StubHandler handler)
    {
        handler = new StubHandler(site.Route);
        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new MaxioAdvancedBillingClientOptions
        {
            // A stub still needs the credential the SDK requires before anything is sent.
            BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" },
            Environment = ServerEnvironment.Us,
        };
        options.Server.Production.Us.Site = "test-site";
        return new MaxioAdvancedBillingClient(httpClient, options);
    }

    /// <summary>
    /// A real UserManager over an in-memory identity store with one user seeded, so the
    /// service's email lookup resolves exactly as it does in production.
    /// </summary>
    public static async Task<UserManager<ApplicationUser>> CreateUserManagerAsync(string userId)
    {
        var identityContext = new AppIdentityDbContext(
            new DbContextOptionsBuilder<AppIdentityDbContext>()
                .UseInMemoryDatabase("maxio-identity-tests-" + Guid.NewGuid())
                .Options);

        var store = new UserStore<ApplicationUser>(identityContext);
        var userManager = new UserManager<ApplicationUser>(
            store,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<ApplicationUser>(),
            Array.Empty<IUserValidator<ApplicationUser>>(),
            Array.Empty<IPasswordValidator<ApplicationUser>>(),
            new UpperNormalizer(),
            new IdentityErrorDescriber(),
            null,
            NullLogger<UserManager<ApplicationUser>>.Instance);

        await store.CreateAsync(new ApplicationUser
        {
            UserName = userId,
            NormalizedUserName = userId.ToUpperInvariant(),
            Email = userId,
            NormalizedEmail = userId.ToUpperInvariant(),
        });

        return userManager;
    }

    private sealed class UpperNormalizer : ILookupNormalizer
    {
        public string NormalizeName(string? name) => name?.ToUpperInvariant() ?? string.Empty;
        public string NormalizeKey(string? key) => key?.ToUpperInvariant() ?? string.Empty;
        public string NormalizeEmail(string? email) => email?.ToUpperInvariant() ?? string.Empty;
    }
}