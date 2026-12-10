using Lamar;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SecurityService.Client;
using System;
using System.Diagnostics.CodeAnalysis;
using TransactionProcessing.ClientProxyBase;
using TransactionProcessing.Shared.General;
using TransactionProcessing.Shared.Serialisation;
using TransactionProcessor.Client;

namespace CallbackHandler.Bootstrapper;

[ExcludeFromCodeCoverage]
public class ClientRegistry : ServiceRegistry
{
    public ClientRegistry(IWebHostEnvironment environment) {
        this.AddHttpContextAccessor();

        Boolean httpClientIgnoreCertificateErrors = environment.IsEnvironment("IntegrationTest");

        this.RegisterHttpClient<ISecurityServiceClient, SecurityServiceClient>(ignoreCertificateErrors: httpClientIgnoreCertificateErrors);
        this.RegisterHttpClient<ITransactionProcessorClient, TransactionProcessorClient>(ignoreCertificateErrors: httpClientIgnoreCertificateErrors);

        Func<String, String> resolver(IServiceProvider container) => serviceName => ConfigurationReader.GetBaseServerUri(serviceName).OriginalString;
        this.AddSingleton<Func<String, String>>(resolver);
    }
}

[ExcludeFromCodeCoverage]
public class SerialiserRegistry : ServiceRegistry
{
    public SerialiserRegistry()
    {
        this.AddSingleton<IStringSerialiser, SystemTextJsonSerializer>();
        this.AddSingleton<Func<Object, String>>(_ => obj => StringSerialiser.Serialise(obj));
        this.AddSingleton<Func<String, Type, Object>>(_ => (str,type) => StringSerialiser.DeserializeObject<Object>(str, type));
        this.AddSingleton(SystemTextJsonSerializer.GetDefaultJsonSerializerOptions());
    }
}