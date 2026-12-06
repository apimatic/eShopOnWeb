using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net.Http;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests;

[TestClass]
public class ProgramTest
{
    private static WebApplicationFactory<Program> _application = Create();

    // The Mindbody sandbox settings come from the PublicApi project's user-secrets (Mindbody:*), never from a file.
    private static WebApplicationFactory<Program> Create() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration(c => c.AddUserSecrets<Program>()));

    public static HttpClient NewClient
    {
        get
        {
            return _application.CreateClient();
        }
    }

    /// <summary>Creates a shopper account in the app's identity store and returns a JWT for it.</summary>
    public static async Task<(string UserName, string Token)> NewShopperAsync()
    {
        var name = $"studio-test-{Guid.NewGuid():N}@example.com";
        _ = _application.CreateClient(); // make sure the host (and its seeded identity store) is up
        using var scope = _application.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var result = await users.CreateAsync(new ApplicationUser { UserName = name, Email = name }, "Pass@word1");
        Assert.IsTrue(result.Succeeded);
        return (name, ApiTokenHelper.CreateToken(name, Array.Empty<string>()));
    }

    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        _application = Create();
    }
}
