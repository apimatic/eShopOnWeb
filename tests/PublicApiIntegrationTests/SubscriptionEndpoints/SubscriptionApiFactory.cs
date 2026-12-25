using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

internal sealed class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    private readonly string _databaseId = Guid.NewGuid().ToString("N");
    private readonly SignupRequestObserver _observer = new();

    public FakeMaxioHandler Maxio { get; } = new();
    public Task SecondSignupDispatched => _observer.SecondSignupDispatched.Task;

    protected override IHost CreateHost(IHostBuilder builder)
    {
        // Avoid development user secrets and supply a disposable signing key before Program reads it.
        builder.UseEnvironment("Testing");
        builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:SigningKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
        }));
        return base.CreateHost(builder);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureLogging(logging => logging.ClearProviders());
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:BaseUrl"] = FakeMaxioHandler.BaseUrl,
            ["Maxio:ProductFamilyHandle"] = FakeMaxioHandler.FamilyHandle,
            ["Maxio:ApiKey"] = "fake-maxio-api-key",
        }));
        builder.ConfigureTestServices(services =>
        {
            ReplaceDatabase<CatalogContext>(services);
            ReplaceDatabase<AppIdentityDbContext>(services);
            services.AddSingleton<IStartupFilter>(_observer);

            // Apply to every factory-created client so a name mismatch fails rather than using the network.
            services.ConfigureAll<HttpClientFactoryOptions>(options =>
            {
                options.HandlerLifetime = Timeout.InfiniteTimeSpan;
                options.HttpMessageHandlerBuilderActions.Add(client =>
                {
                    if (client.Name != "MaxioClient")
                        throw new InvalidOperationException("Expected the MaxioClient named HTTP client.");

                    client.PrimaryHandler = Maxio;
                });
            });
        });
    }

    private void ReplaceDatabase<TContext>(IServiceCollection services) where TContext : DbContext
    {
        services.RemoveAll<DbContextOptions<TContext>>();
        services.AddScoped(_ => new DbContextOptionsBuilder<TContext>()
            .UseInMemoryDatabase($"{typeof(TContext).Name}-{_databaseId}").Options);
    }

    private sealed class SignupRequestObserver : IStartupFilter
    {
        private int _signupRequests;
        public TaskCompletionSource<bool> SecondSignupDispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, dispatch) =>
            {
                // Signal only after dispatching the second POST into the application's pipeline.
                var response = dispatch(context);
                if (HttpMethods.IsPost(context.Request.Method) && context.Request.Path == "/api/subscriptions"
                    && Interlocked.Increment(ref _signupRequests) == 2)
                {
                    SecondSignupDispatched.TrySetResult(true);
                }
                await response;
            });
            next(app);
        };
    }
}
