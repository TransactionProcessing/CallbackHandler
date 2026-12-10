using Lamar;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using TransactionProcessing.Shared.EventStore.Aggregate;
using TransactionProcessing.Shared.General;

namespace CallbackHandler.Bootstrapper;

public static class ServiceRegistryExtensions
{
    public static ServiceRegistry AddCallbackHandlerRegistries(this ServiceRegistry services, IConfigurationRoot configuration, IWebHostEnvironment environment)
    {
        ConfigurationReader.Initialise(configuration);

        services.IncludeRegistry<MediatorRegistry>();
        services.IncludeRegistry(new RepositoryRegistry(configuration));
        services.IncludeRegistry(new MiddlewareRegistry(configuration));
        services.IncludeRegistry<ClientRegistry>(new ClientRegistry(environment));
        services.IncludeRegistry<SerialiserRegistry>();

        TypeProvider.LoadDomainEventsTypeDynamically();

        return services;
    }
}
