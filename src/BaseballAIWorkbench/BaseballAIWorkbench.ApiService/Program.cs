using BaseballAIWorkbench.ApiService;
using BaseballAIWorkbench.ApiService.Services;
using BaseballAIWorkbench.Common.Agents;
using BaseballAIWorkbench.Common.MachineLearning;
using Azure.Identity;
using Microsoft.Extensions.ML;
using OpenAI;
using System.ClientModel.Primitives;

var builder = WebApplication.CreateBuilder(args);

// Add service defaults & Aspire client integrations.
builder.AddServiceDefaults();

// Add services to the container.
builder.Services.AddProblemDetails();
// Register the services required to enforce each endpoint's request timeout.
builder.Services.AddRequestTimeouts();

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// Add Data service (provides historical Baseball data to the application)
builder.Services.AddSingleton<BaseballDataService>();

// Add the ML.NET models and a prediction object pool to the service
builder.Services.AddBaseballPredictionModels();

var aoaiEndPoint = GetRequiredConnectionString(builder.Configuration, "AOAIEndpoint");
var aoaiDeploymentName = GetRequiredConnectionString(builder.Configuration, "AOAIModelDeploymentName");

// AppHost enables managed identity only for Azure deployments. Local development keeps its key.
var useManagedIdentity = builder.Configuration.GetValue<bool>("AzureOpenAI:UseManagedIdentity");
var startupSummary = ApiStartupDiagnostics.Capture(
    builder.Configuration, builder.Environment, useManagedIdentity, aoaiEndPoint, aoaiDeploymentName);
Azure.Core.TokenCredential? aoaiCredential = null;
string? aoaiApiKey = null;
if (useManagedIdentity)
{
    var clientId = builder.Configuration["AZURE_CLIENT_ID"];
    var identity = string.IsNullOrWhiteSpace(clientId)
        ? ManagedIdentityId.SystemAssigned
        : ManagedIdentityId.FromUserAssignedClientId(clientId);
    aoaiCredential = new ManagedIdentityCredential(identity);
}
else
{
    aoaiApiKey = GetRequiredConnectionString(builder.Configuration, "AOAIAPIKey", "AOAIApiKey");
}

builder.Services.AddSingleton<OpenAIClient>(services =>
{
    var options = new OpenAIClientOptions();
    var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("BaseballAIWorkbench.ApiService.StartupAccess");
    options.AddPolicy(new StartupAccessPolicy(logger, startupSummary.AuthenticationMode), PipelinePosition.PerCall);
    return useManagedIdentity
        ? AzureOpenAIClientFactory.Create(aoaiEndPoint, aoaiCredential!, options)
        : AzureOpenAIClientFactory.Create(aoaiEndPoint, aoaiApiKey!, options);
});
builder.Services.AddSingleton(new AzureOpenAIModelOptions(aoaiDeploymentName));
builder.Services.AddSingleton<WebIqMcpToolProvider>();

var app = builder.Build();
var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("BaseballAIWorkbench.ApiService.Startup");
startupSummary.Log(startupLogger);
app.Lifetime.ApplicationStarted.Register(() => startupLogger.LogInformation(new EventId(1001, "ApiStarted"),
    "STARTUP [apiservice] running: Environment={Environment}; Revision={Revision}; Configuration={SourceFile}:{SourceLine}.\n" +
    "  Foundry Resource Name={FoundryResourceName}\n" +
    "  Model Deployment Name={Deployment}",
    startupSummary.Environment, startupSummary.Revision, startupSummary.SourceFile, startupSummary.SourceLine,
    startupSummary.FoundryResourceName, startupSummary.Deployment));

// Configure the HTTP request pipeline.
app.UseExceptionHandler();
// Timeout middleware needs routed endpoint metadata to apply the endpoint's deadline.
app.UseRouting();
app.UseRequestTimeouts();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

var baseballDataSampleService = app.Services.GetRequiredService<BaseballDataService>();
var machineLearningService = app.Services.GetRequiredService<PredictionEnginePool<MLBBaseballBatter, MLBHOFPrediction>>();
var openAIClient = app.Services.GetRequiredService<OpenAIClient>();
var modelOptions = app.Services.GetRequiredService<AzureOpenAIModelOptions>();
var webIqMcpToolProvider = app.Services.GetRequiredService<WebIqMcpToolProvider>();
var loggerFactory = app.Services.GetRequiredService<ILoggerFactory>();
var aiAgents = new AIAgents(machineLearningService, openAIClient, modelOptions, webIqMcpToolProvider, loggerFactory, baseballDataSampleService);

// Define the API Endpoints

//app.MapGet("/Players", aiAgents.GetPlayers)
//    .WithName("GetPlayers")
//    .WithRequestTimeout(TimeSpan.FromSeconds(120));
app.MapPost("/BaseballPlayerAnalysisML", aiAgents.PerformBaseballPlayerAnalysisML)
    .WithName("BaseballPlayerAnalysisML")
    .Produces<AgenticAnalysisResponse>()
    .WithRequestTimeout(TimeSpan.FromSeconds(120));
app.MapPost("/BaseballPlayerAnalysisMultipleAgents", aiAgents.PerformBaseballPlayerAnalysisMupltipleAgents)
    .WithName("BaseballPlayerAnalysisMultipleAgents")
    .Produces<AgenticAnalysisResponse>()
    .WithRequestTimeout(TimeSpan.FromSeconds(180));

// Map the default API routes
app.MapDefaultEndpoints();
app.Run();

static string GetRequiredConnectionString(IConfiguration configuration, string name, params string[] aliases)
{
    foreach (var candidate in new[] { name }.Concat(aliases))
    {
        var value = configuration.GetConnectionString(candidate)
            ?? configuration[$"ConnectionStrings:{candidate}"]
            ?? Environment.GetEnvironmentVariable($"ConnectionStrings__{candidate}");

        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }
    }

    var expectedNames = string.Join(", ", new[] { name }.Concat(aliases).Select(candidate => $"ConnectionStrings__{candidate}"));
    throw new InvalidOperationException($"Missing required connection string. Set one of: {expectedNames}.");
}
