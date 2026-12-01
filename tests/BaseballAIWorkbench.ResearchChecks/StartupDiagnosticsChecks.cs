using System.Collections.Concurrent;
using System.Text.Json;
using BaseballAIWorkbench.ApiService;
using Microsoft.Extensions.FileProviders;

namespace BaseballAIWorkbench.ResearchChecks;

internal static class StartupDiagnosticsChecks
{
    internal static void Run()
    {
        const string key = "PRIVATE_STARTUP_API_KEY";
        const string webIqKey = "PRIVATE_STARTUP_WEBIQ_KEY";
        const string privatePath = "PRIVATE_ENDPOINT_PATH";
        var fixture = Directory.CreateTempSubdirectory("baseball-startup-checks-");
        var environmentKey = "BASEBALL_STARTUP_FIXTURE_AZURE_CLIENT_ID";
        var previousValue = Environment.GetEnvironmentVariable(environmentKey);
        try
        {
            File.WriteAllText(Path.Combine(fixture.FullName, "secrets.json"), JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["ConnectionStrings:AOAIAPIKey"] = key,
                ["ConnectionStrings:WebIQMcpApiKey"] = "ignored-lower-priority-key",
                ["MAIGrounding-MCP:headers:x-apikey"] = webIqKey,
                ["MAIGrounding-MCP:url"] = $"https://private-user:private-password@webiq.example/{privatePath}?x-apikey={webIqKey}#private-fragment"
            }));
            Environment.SetEnvironmentVariable(environmentKey, "11111111-1111-1111-1111-111111111111");
            using var configuration = new ConfigurationManager();
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureOpenAI:UseManagedIdentity"] = "true",
                ["AzureOpenAI:AccountName"] = "fixture-foundry-resource",
                ["ConnectionStrings:AOAIEndpoint"] = "https://lower-priority.example/",
                ["ConnectionStrings:AOAIModelDeploymentName"] = "old-model",
                ["Other:Token"] = "PRIVATE_UNRELATED_TOKEN"
            });
            configuration.AddJsonFile(Path.Combine(fixture.FullName, "secrets.json"));
            configuration.AddEnvironmentVariables("BASEBALL_STARTUP_FIXTURE_");
            configuration.AddCommandLine(["--ConnectionStrings:AOAIModelDeploymentName=fixture-model"]);
            var endpoint = $"https://private-user:private-password@openai.example/{privatePath}?api-key={key}#private-fragment";
            var summary = ApiStartupDiagnostics.Capture(configuration, new FixtureEnvironment("Production"), true,
                endpoint, "fixture-model", @"C:\private-user\source\Program.cs", 42);
            var logger = new CapturingLogger();
            summary.Log(logger);
            Check.That(summary.Environment == "Production" && summary.AuthenticationMode == "ManagedIdentity"
                && summary.IdentityKind == "UserAssigned", "Startup identifies the effective runtime and user-assigned authentication mode");
            Check.That(summary.ClientId == "11111111-1111-1111-1111-111111111111"
                && summary.IdentitySource == "EnvironmentVariablesConfigurationProvider", "Startup identifies the selected identity and its winning provider");
            Check.That(summary.Endpoint == "https://openai.example" && summary.WebIqEndpoint == "https://webiq.example",
                "Startup endpoints omit URL credentials, paths, queries and fragments");
            Check.That(summary.FoundryResourceName == "fixture-foundry-resource"
                && summary.Deployment == "fixture-model" && summary.DeploymentSource == "CommandLineConfigurationProvider",
                "Startup reports the configured Foundry resource and selected model with command-line precedence over stale defaults");
            Check.That(summary.ApiKeyState == "Not used" && summary.ApiKeySource == "Not used"
                && summary.TokenStatus.Contains("Not requested"), "Managed identity startup neither claims token acquisition nor reports an unused API key as selected");
            Check.That(summary.WebIqKeyState == "Configured (value hidden)"
                && summary.WebIqKeySource == "MAIGrounding-MCP:headers:x-apikey via JsonConfigurationProvider (secrets.json)",
                "Startup shares WebIQ credential selection and reports the preferred header key rather than the lower-priority connection string");
            Check.That(summary.SourceFile == "Program.cs" && summary.SourceLine == 42,
                "Code references contain a filename and line without an absolute developer path");
            Check.That(logger.Entries.Single().Message.Contains("Access=Not checked at startup")
                && logger.Entries.Single().Properties.ContainsKey("AuthenticationMode"),
                "Startup is readable and structured, with explicit unverified access status");
            var logged = JsonSerializer.Serialize(summary) + string.Join('\n', logger.Entries.Select(entry =>
                entry.Message + JsonSerializer.Serialize(entry.Properties)));
            foreach (var sensitive in new[] { key, webIqKey, privatePath, "private-user", "private-password", "private-fragment", "PRIVATE_UNRELATED_TOKEN", fixture.FullName })
                Check.That(!logged.Contains(sensitive, StringComparison.Ordinal), "Startup logs never disclose credentials, URL secrets, unrelated configuration or absolute paths");

            configuration.AddCommandLine(["--ConnectionStrings:AOAIAPIKey=" + key]);
            var local = ApiStartupDiagnostics.Capture(configuration, new FixtureEnvironment("Development"), false,
                "https://openai.example", "fixture-model");
            Check.That(local.AuthenticationMode == "ApiKey" && local.ApiKeyState == "Configured (value hidden)"
                && local.ApiKeySource.EndsWith("CommandLineConfigurationProvider", StringComparison.Ordinal),
                "Local startup identifies key authentication and source without returning the key");
            Check.That(local.IdentityKind == "Not used" && local.ClientId == "Not used" && local.SourceLine > 0,
                "Local startup does not imply an unrelated Azure identity is selected and captures the caller line automatically");

            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["AZURE_CLIENT_ID"] = "PRIVATE_INVALID_CLIENT_ID" });
            var invalid = ApiStartupDiagnostics.Capture(configuration, new FixtureEnvironment("Production"), true,
                "not-a-uri", "PRIVATE_MODEL\nINJECTED_LOG");
            Check.That(invalid.ClientId == "Invalid client ID" && invalid.Deployment.Contains("value hidden")
                && invalid.Endpoint == "Invalid endpoint configuration", "Malformed identifiers and endpoints do not enter startup logs verbatim");

            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["AZURE_CLIENT_ID"] = null });
            Check.That(ApiStartupDiagnostics.DescribeSource(configuration, "AZURE_CLIENT_ID") == "MemoryConfigurationProvider",
                "An explicitly null higher-priority provider is not misreported as a lower-priority environment value");
            var system = ApiStartupDiagnostics.Capture(configuration, new FixtureEnvironment("Production"), true,
                "https://openai.example", "fixture-model");
            Check.That(system.IdentityKind == "SystemAssigned", "Missing client ID matches the production client's system-assigned selection");
        }
        finally
        {
            Environment.SetEnvironmentVariable(environmentKey, previousValue);
            fixture.Delete(recursive: true);
        }
        Console.WriteLine("PASS startup diagnostics: effective environment, provider precedence, authentication selection, WebIQ source, caller location, privacy and no remote verification claims.");
    }

    private sealed class FixtureEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "BaseballAIWorkbench.ApiService";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CapturingLogger : ILogger
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Check.That(exception is null, "Startup summaries do not send exception objects to logging providers");
            var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(pair => pair.Key, pair => pair.Value) : new Dictionary<string, object?>();
            Entries.Enqueue(new LogEntry(formatter(state, exception), properties));
        }
    }

    private sealed record LogEntry(string Message, IReadOnlyDictionary<string, object?> Properties);
}
