using KurrentDB.Client;
using Microsoft.Data.SqlClient;
using SecurityService.Client;
using SecurityService.DataTransferObjects;
using TestHosts.Clients;
using TransactionProcessing.Shared.IntegrationTesting;
using TransactionProcessing.Shared.IntegrationTesting.TestContainers;
using TransactionProcessing.Shared.Serialisation;
using TransactionProcessing.UnionResults;
using TransactionProcessor.Client;

namespace CallbackHandler.IntegrationTests.Common;

public class DockerHelper : global::TransactionProcessing.Shared.IntegrationTesting.Docker.NewDockerHelper
{
    public DockerHelper() {
        StringSerialiser.Initialise(new SystemTextJsonSerializer(SystemTextJsonSerializer.GetDefaultJsonSerializerOptions()));
    }

    public ISecurityServiceClient SecurityServiceClient;
    public ITransactionProcessorClient TransactionProcessorClient;
    
    public KurrentDBProjectionManagementClient ProjectionManagementClient;
    
    public String AccessToken;

    public IAgencyBankingClient AgencyBankingClient;
    
    public HttpClient TestHostHttpClient;
    protected override async Task<Result> CreateSubscription(EndpointDefinition endpointDefinition, String indexName, String tag, CancellationToken cancellationToken) {
        if (endpointDefinition == null) {
            return Results.Fail("Endpoint definition must not be null");
        }

        if (this.SubscriptionServiceClient == null) {
            return Results.Fail("SubscriptionServiceClient needs initialised");
        }

        // Check if the endpoint exists already
        SubscriptionApiResponse<IReadOnlyCollection<TransactionProcessing.Shared.IntegrationTesting.EndpointDefinition>> existingEndpoints = await this.SubscriptionServiceClient.GetEndpointsAsync(cancellationToken);
        if (existingEndpoints.IsSuccessStatusCode == false) {
            return Results.Fail($"Error getting existing endpoints Status Code = {existingEndpoints.StatusCode}");
        }


        if (existingEndpoints.Value.SingleOrDefault(s => s.Url == endpointDefinition.Url) == null) {
            // Need to create a new endpoint here
            SubscriptionApiResponse<TransactionProcessing.Shared.IntegrationTesting.EndpointDefinition> result = await this.SubscriptionServiceClient.CreateEndpointAsync(endpointDefinition, cancellationToken);
            if (result.IsSuccessStatusCode == false)
                return Results.Fail($"Error creating endpoint name {endpointDefinition.Name} Status Code = {result.StatusCode}");
        }

        String subscriptionId = $"{indexName}_{endpointDefinition.Name}_{tag}";

        SubscriptionApiResponse<IReadOnlyCollection<SubscriptionDefinition>> subscriptionConfigList = await this.SubscriptionServiceClient.GetSubscriptionConfigurationsAsync(cancellationToken);

        if (!subscriptionConfigList.IsSuccessStatusCode)
            return Results.Fail($"Error getting subscription configurations Status Code = {subscriptionConfigList.StatusCode}");

        if (subscriptionConfigList.Value.SingleOrDefault(x => x.SubscriptionId == subscriptionId) == null) {
            SubscriptionConfigurationRequest subscriptionConfigurationRequest = new();
            subscriptionConfigurationRequest = subscriptionConfigurationRequest with {
                ContinueOnParked = true,
                CheckpointBatchSize = 100,
                EndpointUrl = endpointDefinition.Url,
                RetryDelaySeconds = 5,
                RetryMaxAttempts = 2,
                SecondaryIndexName = indexName,
                SoftDeleteParked = true,
                SubscriptionId = subscriptionId,
                Tag = tag,
                TimeoutSeconds = 60,
            };

            SubscriptionApiResponse<SubscriptionDefinition> result = await this.SubscriptionServiceClient.CreateSubscriptionConfigurationAsync(subscriptionConfigurationRequest, cancellationToken);
            if (result.IsSuccessStatusCode == false)
                return Results.Fail($"Error subscription configuration id {subscriptionConfigurationRequest.SubscriptionId} Status Code = {result.StatusCode}");
        }

        return Results.Ok();
    }
    
    public override async Task StartContainersForScenarioRun(String scenarioName, DockerServices dockerServices, CancellationToken cancellationToken) {
        this.HostTraceFolder = Path.Combine(Directory.GetCurrentDirectory(), "trace");
        await base.StartContainersForScenarioRun(scenarioName, dockerServices, cancellationToken);

        // The shared helper's default subscription list does not include merchant schedules.
        var endpoints = await this.SubscriptionServiceClient.GetEndpointsAsync(cancellationToken);
        if (!endpoints.IsSuccessStatusCode) {
            throw new InvalidOperationException($"Unable to get subscription endpoints: {endpoints.StatusCode}");
        }

        EndpointDefinition transactionProcessorEndpoint = endpoints.Value.Single(
            endpoint => endpoint.Name == "Transaction Processor");
        Result scheduleSubscription = await this.CreateSubscription(
            transactionProcessorEndpoint, "$idx-ce-MerchantScheduleAggregate", "Main", cancellationToken);
        if (!scheduleSubscription.IsSuccess()) {
            throw new InvalidOperationException($"Unable to create merchant schedule subscription: {scheduleSubscription.GetErrorMessage()}");
        }

        // Setup the base address resolvers
        String SecurityServiceBaseAddressResolver(String api) => $"https://127.0.0.1:{this.HostPorts[ContainerType.SecurityService]}";
        String TransactionProcessorBaseAddressResolver(String api) => $"https://127.0.0.1:{this.HostPorts[ContainerType.TransactionProcessor]}";
        String TestHostServiceBaseAddressResolver(String api) => $"https://127.0.0.1:{this.HostPorts[ContainerType.TestHost]}";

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
        this.SecurityServiceClient = new SecurityServiceClient(SecurityServiceBaseAddressResolver, httpClient, Serialise, Deserialise);
        this.TransactionProcessorClient = new TransactionProcessorClient(TransactionProcessorBaseAddressResolver, httpClient, Serialise, Deserialise);
        this.TestHostHttpClient = new HttpClient(clientHandler);
        this.TestHostHttpClient.BaseAddress = new Uri($"https://127.0.0.1:{this.HostPorts[ContainerType.TestHost]}");
        this.AgencyBankingClient = new AgencyBankingClient(TestHostServiceBaseAddressResolver, httpClient, Serialise_CamelCase, this.Deserialise_CamelCase);

        this.ProjectionManagementClient = new KurrentDBProjectionManagementClient(this.ConfigureKurrentDbSettings());

        Result<TokenResponse> bootstrapToken = await this.SecurityServiceClient.GetToken("management-bootstrap", "management-bootstrap-secret", CancellationToken.None);
        
        this.AccessToken = bootstrapToken switch {
            Success<TokenResponse> success => success.Value.AccessToken,
            _ => throw new InvalidOperationException("Unable to obtain the integration-test management bootstrap token.")
        };
    }
    
    public override async Task StopContainersForScenarioRun(DockerServices dockerServices) {
        await base.StopContainersForScenarioRun(dockerServices).ConfigureAwait(false);

        // Shared SQL can contain catalogs from multiple services for this scenario.
        if (!this.UseSharedSql || this.SharedSql is null || this.TestId == Guid.Empty ||
            this.Containers.Count != 0 || this.TestNetworks.Count != 0)
            return;

        SqlServerTestRunFixture sql = this.SharedSql;
        SqlConnectionStringBuilder connectionString = new() {
            DataSource = $"127.0.0.1,{sql.MappedPort}",
            InitialCatalog = "master",
            UserID = sql.UserName,
            Password = sql.Password,
            Encrypt = false,
            Pooling = false,
            ConnectTimeout = 10
        };
        String testIdMarker = $"-{this.TestId:D}";
        List<String> databases = new();
        await using SqlConnection connection = new(connectionString.ConnectionString);
        await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
        await using (SqlCommand find = new("SELECT name FROM sys.databases WHERE CHARINDEX(@testIdMarker, name) > 0", connection)) {
            find.Parameters.AddWithValue("@testIdMarker", testIdMarker);
            await using SqlDataReader reader = await find.ExecuteReaderAsync().ConfigureAwait(false);
            while (await reader.ReadAsync().ConfigureAwait(false)) {
                String name = reader.GetString(0);
                if (IsScenarioDatabase(name, this.TestId))
                    databases.Add(name);
            }
        }

        List<Exception> errors = new();
        foreach (String name in databases) {
            try {
                // Only catalogs with this scenario's ID and an optional resource GUID are eligible.
                await using SqlCommand drop = new(@"
DECLARE @sql nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@name) +
    N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(@name);
EXEC sys.sp_executesql @sql;", connection);
                drop.Parameters.AddWithValue("@name", name);
                drop.CommandTimeout = 120;
                await drop.ExecuteNonQueryAsync().ConfigureAwait(false);
                this.Trace($"Dropped scenario database [{name}]");
            }
            catch (Exception exception) {
                errors.Add(new InvalidOperationException($"Failed to drop scenario database [{name}].", exception));
            }
        }

        if (errors.Count > 0)
            throw new AggregateException("Failed to clean up databases for the scenario.", errors);
    }

    internal static Boolean IsScenarioDatabase(String name, Guid testId) {
        if (testId == Guid.Empty || String.IsNullOrEmpty(name))
            return false;

        String marker = $"-{testId:D}";
        Int32 markerIndex = name.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (markerIndex <= 0)
            return false;

        String suffix = name.Substring(markerIndex + marker.Length);
        return suffix.Length == 0 ||
               (suffix.StartsWith("-", StringComparison.Ordinal) && Guid.TryParseExact(suffix.Substring(1), "D", out _));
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
