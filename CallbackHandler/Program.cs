using CallbackHandler.Bootstrapper;
using CallbackHandler.Endpoints;
using HealthChecks.UI.Client;
using Lamar;
using Lamar.Microsoft.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NLog;
using NLog.Extensions.Logging;
using Sentry.Extensibility;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using TransactionProcessing.ApiDefaults;
using TransactionProcessing.CertificateDefaults;
using TransactionProcessing.Shared.Extensions;
using TransactionProcessing.Shared.General;
using TransactionProcessing.Shared.Logger;
using TransactionProcessing.Shared.Middleware;
using TransactionProcessing.Shared.Serialisation;
using Logger = TransactionProcessing.Shared.Logger.Logger;

namespace CallbackHandler;

[ExcludeFromCodeCoverage]
public static class Program
{
    public static void Main(string[] args)
    {
        FileInfo assemblyFile = new(typeof(Program).Assembly.Location);
        string basePath = assemblyFile.Directory!.FullName;

        ConfigureLogging();

        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        builder.Host.UseWindowsService();
        builder.Host.UseLamar();
        bool isIntegrationTest = builder.Environment.IsEnvironment("IntegrationTest");
        builder.WebHost.UseKestrel();
        
        builder.Logging.AddConsole();
        builder.Logging.AddNLog();

        IConfigurationRoot root = builder.Configuration;
        var existingProviders = root.Providers.ToHashSet();

        // Now get the values from the config
        var trackedProviders = builder.Configuration.TrackConfigurationProviders(configuration =>
        {
            if (isIntegrationTest == false) {
                configuration.AddConfigurationService(options => {
                    string? configServiceUrl = Environment.GetEnvironmentVariable("CONFIG_SERVICE_URL");
                    string baseAddress = string.IsNullOrWhiteSpace(configServiceUrl)
                        ? configuration["ConfigurationHost:BaseAddress"]!
                        : configServiceUrl;
                    options.BaseAddress = new Uri(baseAddress);
                    options.ServiceId = configuration["ConfigurationHost:ServiceId"]!;
                    options.ApiKey = configuration["ConfigurationHost:ApiKey"]!;
                });
            }
            else {
                configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                                                                                        ["HealthMonitoring:Service:ServiceId"] =  "callback-handler",
                                                                                            ["HealthMonitoring:Service:Name"] = "Callback Handler"
                });
            }

            configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                                                                                    ["HealthMonitoring:Service:Version"] =
                                                                                        Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0.0"
                                                                                });

            // Add any other sources you want the endpoint to include here.

        });
        builder.Configuration.AddEnvironmentVariables();
        
        builder.WebHost.ConfigureTransactionProcessingHttps();
        
        ConfigurationReader.Initialise(builder.Configuration);
        ConfigureSentry(builder);

        builder.Host.ConfigureContainer<ServiceRegistry>((context, services) =>
        {
            services.AddCallbackHandlerRegistries(builder.Configuration, builder.Environment);
        });

        WebApplication app = builder.Build();

        LogManager.Setup().LoadConfigurationFromFile("NLog.config");
        NLog.Logger logger = LogManager.GetLogger("CallbackHandler");
        Logger.Initialise(logger, "callbackhandler");
        IConfigurationRoot appConfiguration = (IConfigurationRoot)app.Configuration;
        appConfiguration.LogConfiguration(Logger.LogWarning);
        ConfigurationReader.Initialise(appConfiguration);

        if (app.Environment.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }

        app.UseMiddleware<TenantMiddleware>();
        app.AddRequestResponseLogging();
        app.AddExceptionHandler();
        app.UseRouting();
        

        app.MapCallbackEndpoints();
        app.MapConfigurationEndpoint(trackedProviders);
        app.MapHealthChecks("health", new HealthCheckOptions
        {
            Predicate = _ => true,
            ResponseWriter = TransactionProcessing.Shared.HealthChecks.HealthCheckMiddleware.WriteResponse
        });
        app.MapHealthChecks("healthui", new HealthCheckOptions
        {
            Predicate = _ => true,
            ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse
        });
        app.UseApiDefaults();

        StringSerialiser.Initialise(app.Services.GetRequiredService<IStringSerialiser>());

        app.Run();
    }

    private static void ConfigureLogging()
    {
        string nlogConfigPath = Path.Combine(Directory.GetCurrentDirectory(), "nlog.config");

        LogManager.Setup(b =>
        {
            b.SetupLogFactory(setup =>
            {
                setup.AddCallSiteHiddenAssembly(typeof(NlogLogger).Assembly);
                setup.AddCallSiteHiddenAssembly(typeof(TransactionProcessing.Shared.Logger.Logger).Assembly);
                setup.AddCallSiteHiddenAssembly(typeof(TenantMiddleware).Assembly);
            });
            b.LoadConfigurationFromFile(nlogConfigPath);
        });
    }

    private static void ConfigureSentry(WebApplicationBuilder builder)
    {
        IConfiguration configuration = builder.Configuration;
        IConfigurationSection sentrySection = configuration.GetSection("SentryConfiguration");
        if (sentrySection.Exists() && !builder.Environment.IsDevelopment())
        {
            builder.WebHost.UseSentry(options =>
            {
                options.Dsn = configuration["SentryConfiguration:Dsn"];
                options.SendDefaultPii = true;
                options.MaxRequestBodySize = RequestSize.Always;
                options.CaptureBlockingCalls = ConfigurationReader.GetValueOrDefault("SentryConfiguration", "CaptureBlockingCalls", false);
                options.IncludeActivityData = ConfigurationReader.GetValueOrDefault("SentryConfiguration", "IncludeActivityData", false);
                options.Release = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
            });
        }
    }
}

/*
public static class ConfigurationProviderExtensions {
    public static IReadOnlySet<IConfigurationProvider> TrackConfigurationProviders(
        this ConfigurationManager configuration,
        Action<ConfigurationManager> configure) {
        IConfigurationRoot root = configuration;
        HashSet<IConfigurationProvider> existingProviders = root.Providers.ToHashSet();

        configure(configuration);

        return root.Providers
                   .Where(provider => !existingProviders.Contains(provider))
                   .ToHashSet();
    }
}


public static class ConfigurationEndpointExtensions {
    public static RouteHandlerBuilder MapConfigurationEndpoint(
        this IEndpointRouteBuilder endpoints,
        IEnumerable<IConfigurationProvider> trackedProviders) {
        HashSet<IConfigurationProvider> tracked = trackedProviders.ToHashSet();

        return endpoints.MapGet("/configuration", (IConfiguration configuration, HttpContext context) => {
            context.Response.Headers.CacheControl = "no-store";

            if (configuration is not IConfigurationRoot root) {
                return Results.Problem("The application configuration root is unavailable.");
            }

            IConfigurationProvider[] providers = root.Providers.Reverse().ToArray();

            IEnumerable<KeyValuePair<String, String>> settings = root
                                                                 .AsEnumerable()
                                                                 .Where(setting => {
                                                                     IConfigurationProvider winningProvider = providers.FirstOrDefault(
                                                                         provider => provider.TryGet(setting.Key, out _));

                                                                     return winningProvider is not null && tracked.Contains(winningProvider);
                                                                 });

            using ConfigurationManager filtered = new ConfigurationManager();
            filtered.AddInMemoryCollection(settings);

            Dictionary<String, Object> json = filtered.GetChildren()
                                                      .ToDictionary(section => section.Key, ToJsonValue);

            return Results.Ok(json);
        });
    }

    private static object? ToJsonValue(IConfigurationSection section) {
        IConfigurationSection[] children = section.GetChildren().ToArray();

        if (children.Length == 0) {
            return section.Value;
        }

        bool isArray = children
            .Select((child, index) =>
                child.Key == index.ToString(CultureInfo.InvariantCulture))
            .All(matches => matches);

        if (isArray) {
            return children.Select(ToJsonValue).ToArray();
        }

        return children.ToDictionary(child => child.Key, ToJsonValue);
    }
}

*/
