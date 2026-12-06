using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.FunctionalTests.PublicApi;

public class TestApiApplication : WebApplicationFactory<AuthenticateEndpoint>
{
    private readonly string _environment = "Testing";

    protected override IHost CreateHost(IHostBuilder builder)
    {
        // The API refuses to start without its Maxio settings: map them, at run time, from the sandbox
        // environment variables (no value is stored in the repository).
        MapSetting("Maxio__ApiKey", "MAXIO_API_KEY");
        MapSetting("Maxio__Subdomain", "MAXIO_SITE_SUBDOMAIN");
        MapSetting("Maxio__Environment", "MAXIO_ENVIRONMENT");
        builder.UseEnvironment(_environment);

        // Add mock/test services to the builder here
        builder.ConfigureServices(services =>
        {
            services.AddScoped(sp =>
            {
                // Replace SQLite with in-memory database for tests
                return new DbContextOptionsBuilder<CatalogContext>()
                .UseInMemoryDatabase("DbForPublicApi")
                .UseApplicationServiceProvider(sp)
                .Options;
            });
            services.AddScoped(sp =>
            {
                // Replace SQLite with in-memory database for tests
                return new DbContextOptionsBuilder<AppIdentityDbContext>()
                .UseInMemoryDatabase("IdentityDbForPublicApi")
                .UseApplicationServiceProvider(sp)
                .Options;
            });
        });

        return base.CreateHost(builder);
    }

    private static void MapSetting(string setting, string source)
    {
        if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable(setting)))
        {
            System.Environment.SetEnvironmentVariable(setting, System.Environment.GetEnvironmentVariable(source));
        }
    }
}
