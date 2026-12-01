using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Logging;

internal sealed class AppHostStartupDiagnostics
{
    private readonly Dictionary<IConfigurationProvider, Dictionary<string, string>> _copiedSources = [];

    internal static string Source(
        [CallerFilePath] string file = "",
        [CallerLineNumber] int line = 0)
    {
        var parts = file.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var relative = parts.Length >= 2 ? $"{parts[^2]}/{parts[^1]}" : parts.LastOrDefault() ?? "unknown";
        return $"{relative}:{line}";
    }

    internal void RecordCopiedSources(
        ConfigurationManager destination,
        ConfigurationManager source,
        IEnumerable<string> keys,
        string? sourceLabel = null)
    {
        // Retain only provenance, never copied values or credentials.
        var provider = ((IConfigurationRoot)destination).Providers.Last();
        _copiedSources[provider] = keys.Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(key => key, key => sourceLabel ?? DescribeSource(source, key), StringComparer.OrdinalIgnoreCase);
    }

    internal void Log(
        ILogger<AppHostStartupDiagnostics> logger,
        IDistributedApplicationBuilder builder,
        string connectionStringSource,
        string authenticationSource,
        string webIqSource,
        string accountName,
        string accountResourceGroup,
        [CallerFilePath] string startupFile = "",
        [CallerLineNumber] int startupLine = 0)
    {
        var configuration = builder.Configuration;
        var publish = builder.ExecutionContext.IsPublishMode;
        logger.LogInformation(
            "STARTUP [AppHost] Mode={Mode}; Environment={Environment}; PipelineStep={PipelineStep}; Runtime={Runtime}; Source={Source}",
            publish ? "Publish" : "Run", SafeName(builder.Environment.EnvironmentName),
            SafeName(configuration["Pipeline:Step"]), RuntimeInformation.FrameworkDescription,
            Source(startupFile, startupLine));

        logger.LogInformation(
            "STARTUP [AppHost] Azure OpenAI configuration: Endpoint={Endpoint}; EndpointSource={EndpointSource}; ModelDeployment={ModelDeployment}; ModelSource={ModelSource}; Configuration={Configuration}",
            SafeEndpoint(configuration.GetConnectionString("AOAIEndpoint")),
            DescribeSource(configuration, "ConnectionStrings:AOAIEndpoint"),
            SafeName(configuration.GetConnectionString("AOAIModelDeploymentName")),
            DescribeSource(configuration, "ConnectionStrings:AOAIModelDeploymentName"), connectionStringSource);

        logger.LogInformation(
            "STARTUP [AppHost] Azure OpenAI authentication: Mode={AuthenticationMode}; IdentityResource={IdentityResource}; ApiKeyForwarded={ApiKeyForwarded}; CredentialSource={CredentialSource}; AccessVerification={AccessVerification}; Configuration={Configuration}",
            publish ? "UserAssignedManagedIdentity" : "ApiKey",
            publish ? "apiservice-identity (resolved by deployment)" : "not used",
            !publish && IsConfigured(configuration, "ConnectionStrings:AOAIAPIKey"),
            publish ? "Aspire identity assignment / AZURE_CLIENT_ID" : DescribeSource(configuration, "ConnectionStrings:AOAIAPIKey"),
            "Not checked at AppHost startup; API requests verify data-plane access", authenticationSource);

        if (publish)
        {
            var subscription = configuration["Azure:SubscriptionId"];
            var scope = Guid.TryParse(subscription, out var subscriptionId)
                ? $"/subscriptions/{subscriptionId}/resourceGroups/{SafeName(accountResourceGroup)}/providers/Microsoft.CognitiveServices/accounts/{SafeName(accountName)}"
                : $"Microsoft.CognitiveServices/accounts/{SafeName(accountName)} in resource group {SafeName(accountResourceGroup)}; subscription resolved by deployment";
            logger.LogInformation(
                "STARTUP [AppHost] Azure OpenAI access declaration: ExistingAccount={Account}; ResourceGroup={ResourceGroup}; ExpectedRole={ExpectedRole}; ExpectedRoleScope={ExpectedRoleScope}; Status={Status}; Configuration={Configuration}",
                SafeName(accountName), SafeName(accountResourceGroup), "Cognitive Services OpenAI User", scope,
                "Declared in deployment model; live role assignment and inference access not verified", authenticationSource);
        }

        logger.LogInformation(
            "STARTUP [AppHost] WebIQ authentication: Mode=ApiKey; KeyConfigured={KeyConfigured}; KeySource={KeySource}; AccessVerification={AccessVerification}; Configuration={Configuration}",
            IsConfigured(configuration, "ConnectionStrings:WebIQMcpApiKey"),
            DescribeSource(configuration, "ConnectionStrings:WebIQMcpApiKey"),
            "Not checked at AppHost startup; MCP tool calls verify access", webIqSource);
    }

    private string DescribeSource(IConfiguration configuration, string key)
    {
        if (configuration is not IConfigurationRoot root)
        {
            return "configuration provider unavailable";
        }

        foreach (var provider in root.Providers.Reverse())
        {
            if (!provider.TryGet(key, out var value))
            {
                continue;
            }
            var unset = value is null ? " (unset)" : string.Empty;

            if (_copiedSources.TryGetValue(provider, out var copied) && copied.TryGetValue(key, out var label))
            {
                return label + unset;
            }

            var type = provider.GetType().Name;
            if (type == "CommandLineConfigurationProvider") return "AppHost command-line arguments" + unset;
            if (type == "EnvironmentVariablesConfigurationProvider") return "AppHost process environment" + unset;
            if (type == "JsonStreamConfigurationProvider") return "Aspire saved deployment state" + unset;
            if (provider is JsonConfigurationProvider json)
            {
                var path = json.Source.Path ?? string.Empty;
                var name = Path.GetFileName(path);
                if (name.Equals("secrets.json", StringComparison.OrdinalIgnoreCase)) return "legacy .NET User Secrets" + unset;
                if (name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)) return name + unset;
                // Aspire's environment secrets use <environment>.json. Avoid logging the user-specific path.
                return $"Aspire/configuration JSON ({SafeName(name)}){unset}";
            }
            return type + unset;
        }

        return "not configured";
    }

    private static bool IsConfigured(IConfiguration configuration, string key) =>
        !string.IsNullOrWhiteSpace(configuration[key]);

    private static string SafeName(string? value) => string.IsNullOrWhiteSpace(value)
        ? "not configured"
        : Regex.IsMatch(value, @"\A[A-Za-z0-9_.()\-]{1,200}\z", RegexOptions.CultureInvariant)
            ? value
            : "unexpected value (not logged)";

    private static string SafeEndpoint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "not configured";
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return "invalid endpoint (not logged)";
        }
        return uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
    }
}
