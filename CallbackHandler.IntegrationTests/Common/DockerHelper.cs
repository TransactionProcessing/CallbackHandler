using EventStore.Client;
using KurrentDB.Client;
using SecurityService.Client;
using SecurityService.DataTransferObjects;
using TestHosts.Clients;
using TransactionProcessing.Shared.IntegrationTesting;
using TransactionProcessing.Shared.Serialisation;
using TransactionProcessing.UnionResults;
using TransactionProcessor.Client;

namespace CallbackHandler.IntegrationTests.Common;

public class DockerHelper : global::TransactionProcessing.Shared.IntegrationTesting.TestContainers.DockerHelper
{
    public DockerHelper() {
        StringSerialiser.Initialise(new SystemTextJsonSerializer(SystemTextJsonSerializer.GetDefaultJsonSerializerOptions()));
    }

    public ISecurityServiceClient SecurityServiceClient;
    public ITransactionProcessorClient TransactionProcessorClient;
    
    public KurrentDBProjectionManagementClient ProjectionManagementClient;

    public override Dictionary<String, String> GetAdditionalVariables(ContainerType containerType)
    {
        Dictionary<String, String> variables = base.GetAdditionalVariables(containerType);
        if (containerType == ContainerType.CallbackHandler)
        {
            variables["ASPNETCORE_ENVIRONMENT"] = "IntegrationTest";
        }

        variables["CONFIG_SERVICE_URL"] = $"https://{this.ConfigServiceContainerName}:{DockerPorts.ConfigServiceDockerPort}";

        return variables;
    }

    public String AccessToken;

    public IAgencyBankingClient AgencyBankingClient;
    
    public HttpClient TestHostHttpClient;
    public override async Task CreateSubscriptions(CancellationToken cancellationToken)
    {
        List<(String streamName, String groupName, Int32 maxRetries)> subscriptions = new();
        subscriptions.AddRange(TransactionProcessor.IntegrationTesting.Helpers.SubscriptionsHelper.GetSubscriptions());
        foreach ((String streamName, String groupName, Int32 maxRetries) subscription in subscriptions)
        {
            var x = subscription;
            x.maxRetries = 2;
            await this.CreatePersistentSubscription(x);
        }
    }

    protected override List<String> GetRequiredProjections()
    {
        List<String> requiredProjections = new List<String>();

        requiredProjections.Add("CallbackHandlerEnricher.js");
        requiredProjections.Add("EstateAggregator.js");
        requiredProjections.Add("MerchantAggregator.js");
        requiredProjections.Add("MerchantBalanceCalculator.js");
        requiredProjections.Add("MerchantBalanceProjection.js");

        return requiredProjections;
    }

    public Int32 GetCallbackHandlerPort()
    {
        return this.CallbackHandlerPort;
    }

    protected virtual EventStoreClientSettings ConfigureLegacyEventstoreDbSettings(String username = "admin", String password = "changeit") {
        String connectionString = $"esdb://{username}:{password}@127.0.0.1:{this.KurrentDbHttpPort}";

        connectionString = this.IsSecureKurrentDb switch {
                               true => $"{connectionString}?tls=true&tlsVerifyCert=false",
                               _ => $"{connectionString}?tls=false&tlsVerifyCert=false"
                           };

        return EventStoreClientSettings.Create(connectionString);
    }


    public override async Task StartContainersForScenarioRun(String scenarioName,
                                                       DockerServices dockerServices, CancellationToken cancellationToken) {
        await base.StartContainersForScenarioRun(scenarioName, dockerServices, cancellationToken);

        // Setup the base address resolvers
        String SecurityServiceBaseAddressResolver(String api) => $"https://127.0.0.1:{this.SecurityServicePort}";
        String TransactionProcessorBaseAddressResolver(String api) => $"https://127.0.0.1:{this.TransactionProcessorPort}";
        String TestHostServiceBaseAddressResolver(String api) => $"https://127.0.0.1:{this.TestHostServicePort}";
        HttpClientHandler clientHandler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (message,
                                                         certificate2,
                                                         arg3,
                                                         arg4) => true
        };
        HttpClient httpClient = new HttpClient(clientHandler);
        this.SecurityServiceClient = new SecurityServiceClient(SecurityServiceBaseAddressResolver, httpClient, Serialise, Deserialise);
        this.TransactionProcessorClient = new TransactionProcessorClient(TransactionProcessorBaseAddressResolver, httpClient, Serialise, Deserialise);
        this.ProjectionManagementClient = new KurrentDBProjectionManagementClient(this.ConfigureKurrentDbSettings());
        this.TestHostHttpClient = new HttpClient(clientHandler);
        this.TestHostHttpClient.BaseAddress = new Uri($"https://127.0.0.1:{this.TestHostServicePort}");
        this.AgencyBankingClient = new AgencyBankingClient(TestHostServiceBaseAddressResolver, httpClient, Serialise_CamelCase, this.Deserialise_CamelCase);


        Result<TokenResponse> bootstrapToken = await this.SecurityServiceClient.GetToken("management-bootstrap", "management-bootstrap-secret", CancellationToken.None);
        if (bootstrapToken.Value is not Success<TokenResponse> token || String.IsNullOrWhiteSpace(token.Value?.AccessToken))
        {
            throw new InvalidOperationException("Unable to obtain the integration-test management bootstrap token.");
        }
        this.AccessToken = token.Value.AccessToken;
    }

    String Serialise(Object arg)
    {
        return StringSerialiser.Serialise<Object>(arg, new SerialiserOptions(SerialiserPropertyFormat.SnakeCase));
    }

    Object Deserialise(String arg, Type type)
    {
        return StringSerialiser.DeserializeObject<Object>(arg, type, new SerialiserOptions(SerialiserPropertyFormat.SnakeCase));
    }

    String Serialise_CamelCase(Object arg)
    {
        return StringSerialiser.Serialise<Object>(arg, new SerialiserOptions(SerialiserPropertyFormat.CamelCase));
    }

    Object Deserialise_CamelCase(String arg, Type type)
    {
        return StringSerialiser.DeserializeObject<Object>(arg, type, new SerialiserOptions(SerialiserPropertyFormat.CamelCase));
    }
}
