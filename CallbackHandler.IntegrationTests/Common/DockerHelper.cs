using KurrentDB.Client;
using SecurityService.Client;
using SecurityService.DataTransferObjects;
using TestHosts.Clients;
using TransactionProcessing.Shared.IntegrationTesting;
using TransactionProcessing.Shared.Serialisation;
using TransactionProcessing.UnionResults;
using TransactionProcessor.Client;
using TransactionProcessor.IntegrationTests.Common;
using EndpointDefinition = TransactionProcessor.IntegrationTests.Common.EndpointDefinition;
using SubscriptionConfigurationRequest = TransactionProcessor.IntegrationTests.Common.SubscriptionConfigurationRequest;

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

    public ICatchupServiceClient CatchupServiceClient;

    public HttpClient TestHostHttpClient;
    public override async Task CreateSubscriptions(CancellationToken cancellationToken)
    {
        String CatchupServiceBaseAddressResolver(String api) => $"https://127.0.0.1:{this.SubscriptionServicePort}";
        HttpClientHandler clientHandler = new HttpClientHandler {
                                                                    ServerCertificateCustomValidationCallback = (message,
                                                                                                                 certificate2,
                                                                                                                 arg3,
                                                                                                                 arg4) =>
                                                                    {
                                                                        return true;
                                                                    }
                                                                };
        HttpClient httpClient = new(clientHandler);
        this.CatchupServiceClient = new CatchupServiceClient(CatchupServiceBaseAddressResolver, httpClient);

        // First Step is to setup the endpoints
        EndpointDefinition transactionProcessorEndpoint = new EndpointDefinition( "Transaction Processor", $"https://{this.TransactionProcessorContainerName}:5002/api/domainevents", IgnoreSslErrors: true);
        EndpointDefinition fileProcessorEndpoint = new EndpointDefinition( "File Processor", $"https://{this.FileProcessorContainerName}:5009/api/domainevents", IgnoreSslErrors: true);
        EndpointDefinition messagingServiceEndpoint = new EndpointDefinition( "Messaging Service", $"https://{this.MessagingServiceContainerName}:5006/api/domainevents", IgnoreSslErrors: true);

        List<EndpointDefinition> endpointDefinitions = [transactionProcessorEndpoint, fileProcessorEndpoint, messagingServiceEndpoint];

        var existingEndpoints = await this.CatchupServiceClient.GetEndpointsAsync(cancellationToken);

        foreach (EndpointDefinition endpointDefinition in endpointDefinitions) {
            if (existingEndpoints.Value.SingleOrDefault(x => x.Name == endpointDefinition.Name) == null) {
                var result = await this.CatchupServiceClient.CreateEndpointAsync(endpointDefinition, cancellationToken);
            }
        }

        // Refresh the list of endpoints now 
        existingEndpoints = await this.CatchupServiceClient.GetEndpointsAsync(cancellationToken);

        // Now create any secondary indexes
        String merchantBalanceArchiveIndexName = "merchant-balance-archive-events";

        List<(String IndexName, String endpointName, String tag)> subscriptions = [
        ("$idx-ce-EstateAggregate", "Transaction Processor", "Main"),
        ("$idx-ce-TransactionAggregate", "Transaction Processor", "Main"),
        ("$idx-ce-SettlementAggregate", "Transaction Processor", "Main"),
        ("$idx-ce-VoucherAggregate", "Transaction Processor", "Main"),
        ("$idx-ce-FloatAggregate", "Transaction Processor", "Main"),
        ("$idx-ce-MerchantStatementAggregate", "Transaction Processor", "Main"),
        ("$idx-ce-SettlementAggregate", "Transaction Processor", "Main"),
        ("$idx-ce-ContractAggregate", "Transaction Processor", "Main"),
        ("$idx-ce-MerchantAggregate", "Transaction Processor", "Main"),
        ("$idx-ce-CallbackMessageAggregate", "Transaction Processor", "Main"),
        ("$idx-ce-ReconciliationAggregate", "Transaction Processor", "Main"),
        ("$idx-ce-FileAggregate", "Transaction Processor", "Main"),
        ("$idx-ce-FileImportLogAggregate", "Transaction Processor", "Main"),
        ("$idx-ce-OperatorAggregate", "Transaction Processor", "Main"),

        ("$idx-ce-TransactionAggregate", "Transaction Processor", "Domain"),
        ("$idx-ce-SettlementAggregate", "Transaction Processor", "Domain"),
        ("$idx-ce-FloatAggregate", "Transaction Processor", "Domain"),
        ("$idx-ce-MerchantStatementForDateAggregate", "Transaction Processor", "Domain"),

        ("$idx-ce-EstateAggregate", "Transaction Processor", "Ordered"),
        ("$idx-ce-SettlementAggregate", "Transaction Processor", "Ordered"),
        ("$idx-ce-VoucherAggregate", "Transaction Processor", "Ordered"),
        ("$idx-ce-TransactionAggregate", "Transaction Processor", "Ordered"),
        ("$idx-ce-MerchantStatementAggregate", "Transaction Processor", "Ordered"),
        ($"$idx-user-{merchantBalanceArchiveIndexName}", "Transaction Processor", "Ordered"),

        ("$idx-ce-FileAggregate", "File Processor", "Main"),
        ("$idx-ce-FileImportLogAggregate", "File Processor", "Main"),

        ("$idx-ce-EmailAggregate", "Messaging Service", "Main"),
        ("$idx-ce-SMSAggregate", "Messaging Service", "Main"),
        ];

        foreach ((String IndexName, String endpointName, String tag) subscription in subscriptions) {
            var endpoint = existingEndpoints.Value.SingleOrDefault(x => x.Name == subscription.endpointName);

            String subscriptionId = $"{subscription.IndexName}_{subscription.endpointName}_{subscription.tag}";

            var subscriptionConfigList = await this.CatchupServiceClient.GetSubscriptionConfigurationsAsync(cancellationToken);

            if (subscriptionConfigList.Value.SingleOrDefault(x => x.SubscriptionId == subscriptionId) == null) {
                SubscriptionConfigurationRequest subscriptionConfigurationRequest = new();
                subscriptionConfigurationRequest = subscriptionConfigurationRequest with {
                    ContinueOnParked = true,
                    CheckpointBatchSize = 100,
                    EndpointUrl = endpoint.Url,
                    RetryDelaySeconds = 5,
                    RetryMaxAttempts = 2,
                    SecondaryIndexName = subscription.IndexName,
                    SoftDeleteParked = true,
                    SubscriptionId = subscriptionId,
                    Tag = subscription.tag,
                    TimeoutSeconds = 30,
                };

                var result = await this.CatchupServiceClient.CreateSubscriptionConfigurationAsync(subscriptionConfigurationRequest, cancellationToken);
            }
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

    //protected virtual EventStoreClientSettings ConfigureLegacyEventstoreDbSettings(String username = "admin", String password = "changeit") {
    //    String connectionString = $"esdb://{username}:{password}@127.0.0.1:{this.KurrentDbHttpPort}";

    //    connectionString = this.IsSecureKurrentDb switch {
    //                           true => $"{connectionString}?tls=true&tlsVerifyCert=false",
    //                           _ => $"{connectionString}?tls=false&tlsVerifyCert=false"
    //                       };

    //    return EventStoreClientSettings.Create(connectionString);
    //}


    protected override async Task OnScenarioStarted(String scenarioName,
                                                     DockerServices dockerServices, CancellationToken cancellationToken) {
        await base.OnScenarioStarted(scenarioName, dockerServices, cancellationToken);

        HttpClientHandler clientHandler = new HttpClientHandler {
                                                                    ServerCertificateCustomValidationCallback = (message,
                                                                                                                 certificate2,
                                                                                                                 arg3,
                                                                                                                 arg4) =>
                                                                    {
                                                                        return true;
                                                                    }
                                                                };
        HttpClient httpClient = new(clientHandler);
        // Setup the base address resolvers
        String SecurityServiceBaseAddressResolver(String api) => $"https://127.0.0.1:{this.SecurityServicePort}";
        String TransactionProcessorBaseAddressResolver(String api) => $"https://127.0.0.1:{this.TransactionProcessorPort}";
        String TestHostServiceBaseAddressResolver(String api) => $"https://127.0.0.1:{this.TestHostServicePort}";
        
        this.SecurityServiceClient = new SecurityServiceClient(SecurityServiceBaseAddressResolver, httpClient, Serialise, Deserialise);
        this.TransactionProcessorClient = new TransactionProcessorClient(TransactionProcessorBaseAddressResolver, httpClient, Serialise, Deserialise);
        this.ProjectionManagementClient = new KurrentDBProjectionManagementClient(this.ConfigureKurrentDbSettings());
        this.TestHostHttpClient = new HttpClient(clientHandler);
        this.TestHostHttpClient.BaseAddress = new Uri($"https://127.0.0.1:{this.TestHostServicePort}");
        this.AgencyBankingClient = new AgencyBankingClient(TestHostServiceBaseAddressResolver, httpClient, Serialise_CamelCase, this.Deserialise_CamelCase);


        Result<TokenResponse> bootstrapToken = await this.SecurityServiceClient.GetToken("management-bootstrap", "management-bootstrap-secret", cancellationToken);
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
