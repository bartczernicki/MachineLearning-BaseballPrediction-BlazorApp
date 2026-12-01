using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Configuration.Json;

namespace BaseballAIWorkbench.ApiService;

internal static class ApiStartupDiagnostics
{
    internal static ApiStartupSummary Capture(
        IConfiguration configuration, IHostEnvironment environment, bool useManagedIdentity,
        string endpoint, string deployment,
        [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
    {
        var clientId = configuration["AZURE_CLIENT_ID"];
        var keySource = useManagedIdentity ? null : "ConnectionStrings:AOAIAPIKey";
        var webIqKeySource = WebIqMcpToolProvider.GetConfiguredApiKeySource(configuration);
        string webIqEndpoint;
        try
        {
            webIqEndpoint = SafeOrigin(WebIqMcpToolProvider.GetMcpEndpoint(configuration).AbsoluteUri);
        }
        catch (InvalidOperationException)
        {
            webIqEndpoint = "Invalid endpoint configuration";
        }

        return new ApiStartupSummary(
            SafeIdentifier(environment.EnvironmentName), RuntimeInformation.FrameworkDescription,
            typeof(ApiStartupDiagnostics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown",
            SafeIdentifier(configuration["CONTAINER_APP_REVISION"], "local / not supplied"),
            SafeIdentifier(configuration["AzureOpenAI:AccountName"]),
            useManagedIdentity ? "ManagedIdentity" : "ApiKey",
            DescribeSource(configuration, "AzureOpenAI:UseManagedIdentity"),
            useManagedIdentity ? (string.IsNullOrWhiteSpace(clientId) ? "SystemAssigned" : "UserAssigned") : "Not used",
            useManagedIdentity && !string.IsNullOrWhiteSpace(clientId)
                ? (Guid.TryParse(clientId, out var parsedId) ? parsedId.ToString("D") : "Invalid client ID") : "Not used",
            useManagedIdentity ? DescribeSource(configuration, "AZURE_CLIENT_ID") : "Not used",
            SafeOrigin(endpoint), DescribeSource(configuration, "ConnectionStrings:AOAIEndpoint"),
            SafeIdentifier(deployment), DescribeSource(configuration, "ConnectionStrings:AOAIModelDeploymentName"),
            useManagedIdentity ? "Not used" : (string.IsNullOrWhiteSpace(configuration[keySource!]) ? "Missing" : "Configured (value hidden)"),
            keySource is null ? "Not used" : keySource + " via " + DescribeSource(configuration, keySource),
            useManagedIdentity ? "Not requested at startup (lazy acquisition)" : "Not applicable",
            webIqEndpoint, webIqKeySource is null ? "Missing" : "Configured (value hidden)",
            webIqKeySource is null ? "Not configured" : webIqKeySource + " via " + DescribeSource(configuration, webIqKeySource),
            FileName(sourceFile), sourceLine);
    }

    internal static string DescribeSource(IConfiguration configuration, string key)
    {
        if (configuration is IConfigurationRoot root)
        {
            foreach (var provider in root.Providers.Reverse())
            {
                if (!provider.TryGet(key, out _)) continue;
                return provider is JsonConfigurationProvider json
                    ? $"{provider.GetType().Name} ({FileName(json.Source.Path)})"
                    : provider.GetType().Name;
            }
        }

        return key.Contains("__", StringComparison.Ordinal) && Environment.GetEnvironmentVariable(key) is not null
            ? "Process environment fallback" : "Not configured / default";
    }

    internal static string SafeOrigin(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            return "Invalid endpoint configuration";
        // Paths, user information, query strings and fragments can contain credentials.
        return new UriBuilder(uri.Scheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port).Uri.GetLeftPart(UriPartial.Authority);
    }

    private static string SafeIdentifier(string? value, string missing = "Not configured") =>
        string.IsNullOrWhiteSpace(value) ? missing :
        value.Length <= 128 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')
            ? value : "Invalid identifier (value hidden)";

    private static string FileName(string? value) => Path.GetFileName(value?.Replace('\\', '/')) ?? "unknown";
}

internal sealed record ApiStartupSummary(
    string Environment, string Runtime, string Version, string Revision,
    string FoundryResourceName,
    string AuthenticationMode, string AuthenticationSource, string IdentityKind, string ClientId, string IdentitySource,
    string Endpoint, string EndpointSource, string Deployment, string DeploymentSource,
    string ApiKeyState, string ApiKeySource, string TokenStatus,
    string WebIqEndpoint, string WebIqKeyState, string WebIqKeySource,
    string SourceFile, int SourceLine)
{
    internal void Log(ILogger logger) => logger.LogInformation(new EventId(1000, "ApiStartupSummary"),
        "STARTUP [apiservice] configuration\n" +
        "  Environment={Environment}; Runtime={Runtime}; Version={Version}; Revision={Revision}\n" +
        "  Foundry Resource Name={FoundryResourceName}\n" +
        "  OpenAI: Auth={AuthenticationMode} via {AuthenticationSource}; Identity={IdentityKind}; ClientId={ClientId}; IdentitySource={IdentitySource}\n" +
        "  OpenAI: Endpoint={Endpoint} via {EndpointSource}; Model={Deployment} via {DeploymentSource}\n" +
        "  OpenAI: ApiKey={ApiKeyState}; KeySource={ApiKeySource}; Token={TokenStatus}\n" +
        "  OpenAI: Access=Not checked at startup; the first real request reports its result separately.\n" +
        "  WebIQ: Endpoint={WebIqEndpoint}; ApiKey={WebIqKeyState}; KeySource={WebIqKeySource}; Access=Not checked at startup\n" +
        "  Configuration code={SourceFile}:{SourceLine}",
        Environment, Runtime, Version, Revision, FoundryResourceName, AuthenticationMode, AuthenticationSource, IdentityKind, ClientId, IdentitySource,
        Endpoint, EndpointSource, Deployment, DeploymentSource, ApiKeyState, ApiKeySource, TokenStatus,
        WebIqEndpoint, WebIqKeyState, WebIqKeySource, SourceFile, SourceLine);
}
