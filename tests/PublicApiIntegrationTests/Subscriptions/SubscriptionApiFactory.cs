using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;

namespace PublicApiIntegrationTests.Subscriptions;

internal sealed class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    private readonly string _databaseId = Guid.NewGuid().ToString("N");
    private readonly SubscribeRequestObserver _observer = new();
    public FakeMaxioClient Maxio { get; } = new();
    public Task SecondSubscribeRequestEntered => _observer.SecondRequestEntered;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Program reads its signing key before WebApplicationFactory app configuration is applied.
        // Development permits the example key used by ApiTokenHelper during that startup step.
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                // ApiTokenHelper signs with the repository's example key, not a real credential.
                ["Jwt:Key"] = AuthorizationConstants.JWT_SECRET_KEY,
                ["baseUrls:apiBase"] = "https://localhost/api/",
                ["baseUrls:webBase"] = "https://localhost/"
            }));
        builder.ConfigureServices(services =>
        {
            // The app's default in-memory database names are shared; give each host its own stores.
            services.RemoveAll<DbContextOptions<CatalogContext>>();
            services.RemoveAll<CatalogContext>();
            services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase("subscriptions-catalog-" + _databaseId));
            services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
            services.RemoveAll<AppIdentityDbContext>();
            services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase("subscriptions-identity-" + _databaseId));
            services.RemoveAll<IMaxioClient>();
            services.AddSingleton<IMaxioClient>(Maxio);
            // Do not let a developer's configured signing key invalidate ApiTokenHelper tokens.
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                options.TokenValidationParameters.IssuerSigningKey =
                    new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY)));
            services.AddSingleton<IStartupFilter>(_observer);
        });
    }

    public HttpClient NewClient(string? token = null)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    // Observe arrival before the application's pipeline, even if the service serializes requests.
    private sealed class SubscribeRequestObserver : IStartupFilter
    {
        private int _count;
        private readonly TaskCompletionSource<bool> _secondRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task SecondRequestEntered => _secondRequest.Task;

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, invokeNext) =>
            {
                if (context.Request.Method == "POST" && context.Request.Path == "/api/subscriptions" &&
                    Interlocked.Increment(ref _count) == 2)
                    _secondRequest.TrySetResult(true);
                await invokeNext();
            });
            next(app);
        };
    }
}
