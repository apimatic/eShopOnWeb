using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using BlazorShared;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Logging;
using Microsoft.eShopWeb.PublicApi;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.Middleware;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using MinimalApi.Endpoint.Configurations.Extensions;
using MinimalApi.Endpoint.Extensions;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddEndpoints();

// Use to force loading of appsettings.json of test project
builder.Configuration.AddConfigurationFile("appsettings.test.json");
builder.Logging.AddConsole();

// The four Maxio settings are bound from the "Maxio" section. The deployment's named
// environment variables are mapped here so the same build works against any site/catalog;
// .NET user-secrets remain the development fallback. No value is stored in this repository.
var maxioEnvironmentValues = new Dictionary<string, string?>();
foreach (var (variable, configKey) in new[]
{
    ("MAXIO_API_KEY", "Maxio:ApiKey"),
    ("MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain"),
    ("MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle")
})
{
    var value = Environment.GetEnvironmentVariable(variable);
    if (!string.IsNullOrWhiteSpace(value))
    {
        maxioEnvironmentValues[configKey] = value;
    }
}

if (maxioEnvironmentValues.Count > 0)
{
    builder.Configuration.AddInMemoryCollection(maxioEnvironmentValues);
}

var maxioSection = builder.Configuration.GetSection("Maxio");
var maxioOptions = maxioSection.Get<MaxioOptions>() ?? new MaxioOptions();
ValidateMaxioOptions(maxioOptions); // fail fast, before the host starts serving requests
builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(maxioOptions));
builder.Services.AddOptions<MaxioOptions>()
    .Bind(maxioSection)
    .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey) &&
                   !string.IsNullOrWhiteSpace(o.Subdomain) &&
                   !string.IsNullOrWhiteSpace(o.ProductFamilyHandle),
        "Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle are required.")
    .ValidateOnStart();

Microsoft.eShopWeb.Infrastructure.Dependencies.ConfigureServices(builder.Configuration, builder.Services);

builder.Services.AddIdentity<ApplicationUser, IdentityRole>()
        .AddEntityFrameworkStores<AppIdentityDbContext>()
        .AddDefaultTokenProviders();

builder.Services.AddScoped(typeof(IRepository<>), typeof(EfRepository<>));
builder.Services.AddScoped(typeof(IReadRepository<>), typeof(EfRepository<>));
builder.Services.Configure<CatalogSettings>(builder.Configuration);
var catalogSettings = builder.Configuration.Get<CatalogSettings>() ?? new CatalogSettings();
builder.Services.AddSingleton<IUriComposer>(new UriComposer(catalogSettings));
builder.Services.AddScoped(typeof(IAppLogger<>), typeof(LoggerAdapter<>));
builder.Services.AddScoped<ITokenClaimsService, IdentityTokenClaimService>();

// One long-lived SDK client. Options are captured when it is first resolved; a rotated
// Maxio key therefore takes effect on process restart (documented operational posture).
builder.Services.AddMaxioAdvancedBillingClient(options =>
    {
        options.BasicAuth = new BasicAuthCredentials
        {
            Username = maxioOptions.ApiKey,
            Password = "x" // Maxio Advanced Billing Basic auth password (fixed by the provider)
        };

        // The SDK has no sandbox environment member: sandbox vs live is a site/base-URL choice.
        var environment = string.Equals(
            Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT"), "EU", StringComparison.OrdinalIgnoreCase)
            ? ServerEnvironment.Eu
            : ServerEnvironment.Us;
        options.Environment = environment;

        if (!string.IsNullOrWhiteSpace(maxioOptions.BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = maxioOptions.BaseUrl;
            options.Server.Production.Eu.BaseUrl = maxioOptions.BaseUrl;
        }
        else
        {
            options.Server.Production.Us.Site = maxioOptions.Subdomain;
            options.Server.Production.Eu.Site = maxioOptions.Subdomain;
        }

        options.Timeout = TimeSpan.FromSeconds(8);         // per attempt, not per request
        options.Retry = new RetryOptions
        {
            MaxRetries = 2,
            Delay = TimeSpan.FromMilliseconds(500),
            BackoffFactor = 2
        };
        options.Logging = options.Logging with
        {
            LoggerFactory = null, // AddMaxioAdvancedBillingClient fills this from the container
            LogRequestBody = false,
            RedactedKeys = options.Logging.RedactedKeys
                .Concat(new[] { "email", "first_name", "last_name", "address", "phone", "reference" })
                .ToArray()
        };
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });

builder.Services.AddScoped<IMaxioGateway, MaxioGateway>();
builder.Services.AddScoped<ISubscriptionService, SubscriptionService>();
builder.Services.AddScoped<ISubscriptionIdentityResolver, SubscriptionIdentityResolver>();

var configSection = builder.Configuration.GetRequiredSection(BaseUrlConfiguration.CONFIG_NAME);
builder.Services.Configure<BaseUrlConfiguration>(configSection);
var baseUrlConfig = configSection.Get<BaseUrlConfiguration>();

builder.Services.AddMemoryCache();

var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
builder.Services.AddAuthentication(config =>
{
    config.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(config =>
{
    config.RequireHttpsMetadata = false;
    config.SaveToken = true;
    config.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(key),
        ValidateIssuer = false,
        ValidateAudience = false
    };
});

const string CORS_POLICY = "CorsPolicy";
builder.Services.AddCors(options =>
{
    options.AddPolicy(name: CORS_POLICY,
        corsPolicyBuilder =>
        {
            corsPolicyBuilder.WithOrigins(baseUrlConfig!.WebBase.Replace("host.docker.internal", "localhost").TrimEnd('/'));
            corsPolicyBuilder.AllowAnyMethod();
            corsPolicyBuilder.AllowAnyHeader();
        });
});

builder.Services.AddControllers();
builder.Services.AddAutoMapper(typeof(MappingProfile).Assembly);
builder.Configuration.AddEnvironmentVariables();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "My API", Version = "v1" });
    c.EnableAnnotations();
    c.SchemaFilter<CustomSchemaFilters>();
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = @"JWT Authorization header using the Bearer scheme. \r\n\r\n 
                      Enter 'Bearer' [space] and then your token in the text input below.
                      \r\n\r\nExample: 'Bearer 12345abcdef'",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });

    c.AddSecurityRequirement(new OpenApiSecurityRequirement()
            {
                    {
                        new OpenApiSecurityScheme
                        {
                            Reference = new OpenApiReference
                            {
                                Type = ReferenceType.SecurityScheme,
                                Id = "Bearer"
                            },
                            Scheme = "oauth2",
                            Name = "Bearer",
                            In = ParameterLocation.Header,

                        },
                        new List<string>()
                    }
            });
});

var app = builder.Build();

app.Logger.LogInformation("PublicApi App created...");

app.Logger.LogInformation("Seeding Database...");

using (var scope = app.Services.CreateScope())
{
    var scopedProvider = scope.ServiceProvider;
    try
    {
        var catalogContext = scopedProvider.GetRequiredService<CatalogContext>();
        await CatalogContextSeed.SeedAsync(catalogContext, app.Logger);

        var userManager = scopedProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roleManager = scopedProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var identityContext = scopedProvider.GetRequiredService<AppIdentityDbContext>();
        await AppIdentityDbContextSeed.SeedAsync(identityContext, userManager, roleManager);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "An error occurred seeding the DB.");
    }
}

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

app.UseMiddleware<ExceptionMiddleware>();

app.UseHttpsRedirection();

app.UseRouting();

app.UseCors(CORS_POLICY);

app.UseAuthentication();
app.UseAuthorization();

// Enable middleware to serve generated Swagger as a JSON endpoint.
app.UseSwagger();

// Enable middleware to serve swagger-ui (HTML, JS, CSS, etc.), 
// specifying the Swagger JSON endpoint.
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "My API V1");
});

app.MapControllers();
app.MapEndpoints();

app.Logger.LogInformation("LAUNCHING PublicApi");
app.Run();

static void ValidateMaxioOptions(MaxioOptions options)
{
    // Name the missing setting; never echo a configured value (including a masked one).
    if (string.IsNullOrWhiteSpace(options.ApiKey))
    {
        throw new InvalidOperationException(
            "Maxio:ApiKey is not configured. Set MAXIO_API_KEY (or the .NET user-secret) before starting.");
    }

    if (string.IsNullOrWhiteSpace(options.Subdomain))
    {
        throw new InvalidOperationException(
            "Maxio:Subdomain is not configured. Set MAXIO_SITE_SUBDOMAIN (or the .NET user-secret) before starting.");
    }

    if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
    {
        throw new InvalidOperationException(
            "Maxio:ProductFamilyHandle is not configured. Set MAXIO_DEFAULT_PRODUCT_FAMILY (or the .NET user-secret) before starting.");
    }
}

public partial class Program { }
