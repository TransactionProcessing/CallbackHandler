using NLog;
using Reqnroll;
using TransactionProcessing.Shared.IntegrationTesting;
using TransactionProcessing.Shared.Logger;

namespace CallbackHandler.IntegrationTests.Common;

[Binding]
[Scope(Tag = "base")]
public class GenericSteps
{
    private readonly ScenarioContext ScenarioContext;

    private readonly TestingContext TestingContext;

    public GenericSteps(ScenarioContext scenarioContext,
                        TestingContext testingContext)
    {
        this.ScenarioContext = scenarioContext;
        this.TestingContext = testingContext;
    }

    [BeforeScenario()]
    public async Task StartSystem()
    {
        // Initialise a logger
        String scenarioName = this.ScenarioContext.ScenarioInfo.Title.Replace(" ", String.Empty);
        NlogLogger logger = new();
        logger.Initialise(LogManager.GetLogger(scenarioName), scenarioName);
        LogManager.Setup().SetupLogFactory(setup =>
            setup.AddCallSiteHiddenAssembly(typeof(NlogLogger).Assembly));

        DockerServices dockerServices = DockerServices.SecurityService | DockerServices.TransactionProcessor | 
                                        DockerServices.CallbackHandler | DockerServices.KurrentDb |
                                        DockerServices.SqlServer | DockerServices.TestHost | DockerServices.ConfigurationService
                                        | DockerServices.SubscriptionService; 

        this.TestingContext.DockerHelper = new DockerHelper();
        this.TestingContext.DockerHelper.Logger = logger;
        this.TestingContext.Logger = logger;
        this.TestingContext.DockerHelper.RequiredDockerServices = dockerServices;
        this.TestingContext.Logger.LogInformation("About to Start Global Setup");

        await Setup.GlobalSetup(this.TestingContext.DockerHelper);

        this.TestingContext.DockerHelper.DockerCredentials = Setup.DockerCredentials;
        this.TestingContext.DockerHelper.SqlCredentials = Setup.SqlCredentials;
        this.TestingContext.DockerHelper.SqlServerContainerName = "sharedsqlserver";

        this.TestingContext.DockerHelper.SetImageDetails(ContainerType.CallbackHandler, ("callbackhandler", false));

        this.TestingContext.Logger = logger;
        this.TestingContext.Logger.LogInformation($"About to Start Containers for Scenario Run [{this.ScenarioContext.ScenarioInfo.Title}]");
        await this.TestingContext.DockerHelper.StartContainersForScenarioRun(scenarioName, dockerServices, CancellationToken.None).ConfigureAwait(false);
        this.TestingContext.Logger.LogInformation("Containers for Scenario Run Started");
    }

    [AfterScenario()]
    public async Task StopSystem()
    {
        DockerServices dockerSharedServices = DockerServices.None;

        this.TestingContext.Logger.LogInformation("About to Stop Containers for Scenario Run");
        await this.TestingContext.DockerHelper.StopContainersForScenarioRun(dockerSharedServices).ConfigureAwait(false);
        this.TestingContext.Logger.LogInformation($"Containers for Scenario Run [{this.ScenarioContext.ScenarioInfo.Title}] Stopped Status is [{this.ScenarioContext.ScenarioExecutionStatus}]");

    }

}