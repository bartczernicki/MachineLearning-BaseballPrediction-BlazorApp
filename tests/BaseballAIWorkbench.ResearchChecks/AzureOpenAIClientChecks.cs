using Azure.Core;
using System.ClientModel.Primitives;
using System.Text.Json;
using BaseballAIWorkbench.ApiService;
using Microsoft.Extensions.AI;
using OpenAI;

namespace BaseballAIWorkbench.ResearchChecks;

internal static class AzureOpenAIClientChecks
{
    private const string FixtureKey = "offline-gateway-key";
    private const string FixtureToken = "offline-managed-identity-token";
    private const string Deployment = "configured-model-deployment";

    public static async Task RunAsync()
    {
        foreach (var (endpoint, expectedUrl) in new[]
        {
            ("https://fixture.invalid", "https://fixture.invalid/openai/v1/responses"),
            ("https://fixture.invalid/", "https://fixture.invalid/openai/v1/responses"),
            ("https://fixture.invalid/gateway", "https://fixture.invalid/gateway/openai/v1/responses"),
            ("https://fixture.invalid/gateway/", "https://fixture.invalid/gateway/openai/v1/responses"),
            ("https://fixture.invalid/openai/v1", "https://fixture.invalid/openai/v1/responses"),
            ("https://fixture.invalid/openai/v1/", "https://fixture.invalid/openai/v1/responses"),
            ("https://fixture.invalid/gateway/openai/v1", "https://fixture.invalid/gateway/openai/v1/responses"),
            ("https://fixture.invalid/gateway/openai/v1/", "https://fixture.invalid/gateway/openai/v1/responses")
        })
        {
            foreach (var useIdentity in new[] { false, true })
            {
                using var handler = new RequestFixture(expectedUrl, useIdentity);
                using var httpClient = new HttpClient(handler);
                var options = CreateOptions(httpClient);
                var credential = new RecordingTokenCredential();
                var client = useIdentity
                    ? AzureOpenAIClientFactory.Create(endpoint, credential, options)
                    : AzureOpenAIClientFactory.Create(endpoint, FixtureKey, options);
                Check.That(credential.AsyncCalls == 0, "Client construction does not request an access token");
#pragma warning disable OPENAI001 // Exercise the same Responses adapter as the application.
                using var chatClient = client.GetResponsesClient().AsIChatClient(Deployment);
#pragma warning restore OPENAI001
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var response = await chatClient.GetResponseAsync(
                    [new ChatMessage(ChatRole.User, "Reply with OK.")], cancellationToken: timeout.Token);
                Check.That(handler.Calls == 1 && response.Text == "OK",
                    $"Configured endpoint {endpoint} completes exactly one model request using {(useIdentity ? "identity" : "API-key")} authentication");
                if (useIdentity)
                {
                    Check.That(credential.AsyncCalls == 1 && credential.SyncCalls == 0,
                        "Async Responses requests acquire a token asynchronously");
                    Check.That(credential.Scopes.SequenceEqual(["https://cognitiveservices.azure.com/.default"]),
                        "Identity requests use the Azure OpenAI cognitive-services audience");
                }
            }
        }

        await VerifyTokenCancellationAsync();
        Console.WriteLine("PASS Azure OpenAI client: resource and gateway paths, existing v1 endpoints, API-key and identity authentication, token scope/cancellation, and configured deployment reach the Responses request.");
    }

    private static OpenAIClientOptions CreateOptions(HttpClient httpClient) => new()
    {
        Transport = new HttpClientPipelineTransport(httpClient),
        RetryPolicy = new ClientRetryPolicy(0)
    };

    private static async Task VerifyTokenCancellationAsync()
    {
        using var handler = new RequestFixture("https://fixture.invalid/openai/v1/responses", useIdentity: true);
        using var httpClient = new HttpClient(handler);
        var credential = new RecordingTokenCredential(waitForCancellation: true);
        var client = AzureOpenAIClientFactory.Create("https://fixture.invalid", credential, CreateOptions(httpClient));
#pragma warning disable OPENAI001
        using var chatClient = client.GetResponsesClient().AsIChatClient(Deployment);
#pragma warning restore OPENAI001
        using var cancellation = new CancellationTokenSource();
        var pending = chatClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Canceled fixture request.")], cancellationToken: cancellation.Token);
        await credential.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(10));
            throw new InvalidOperationException("Canceled token acquisition unexpectedly completed a model request.");
        }
        catch (OperationCanceledException)
        {
            Check.That(credential.ObservedCancellation.IsCancellationRequested && handler.Calls == 0,
                "Canceling token acquisition reaches the credential and prevents the outbound model request");
        }
    }

    private sealed class RecordingTokenCredential(bool waitForCancellation = false) : TokenCredential
    {
        public int AsyncCalls { get; private set; }
        public int SyncCalls { get; private set; }
        public string[] Scopes { get; private set; } = [];
        public CancellationToken ObservedCancellation { get; private set; }
        public TaskCompletionSource RequestStarted { get; } = Check.Signal();

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            SyncCalls++;
            return new AccessToken(FixtureToken, DateTimeOffset.UtcNow.AddHours(1));
        }

        public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            AsyncCalls++;
            Scopes = requestContext.Scopes;
            ObservedCancellation = cancellationToken;
            RequestStarted.TrySetResult();
            if (waitForCancellation)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return new AccessToken(FixtureToken, DateTimeOffset.UtcNow.AddHours(1));
        }
    }

    private sealed class RequestFixture(string expectedUrl, bool useIdentity) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Check.That(request.Method == HttpMethod.Post && request.RequestUri?.AbsoluteUri == expectedUrl,
                "Responses preserves the configured endpoint path and appends its route exactly once");
            if (useIdentity)
            {
                Check.That(request.Headers.Authorization is { Scheme: "Bearer", Parameter: FixtureToken },
                    "Identity authentication sends the credential's access token as Bearer");
                Check.That(!request.Headers.Contains("api-key"),
                    "Identity authentication never sends an API-key header");
            }
            else
            {
                Check.That(request.Headers.TryGetValues("api-key", out var keys) && keys.SequenceEqual([FixtureKey]),
                    "Responses authenticates using the configured api-key header");
                Check.That(request.Headers.Authorization is null,
                    "API-key authentication does not send an incompatible Bearer credential");
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Check.That(body.RootElement.GetProperty("model").GetString() == Deployment,
                "Responses sends the configured Azure deployment name");
            return ScriptedResponses.Message("OK");
        }
    }
}
