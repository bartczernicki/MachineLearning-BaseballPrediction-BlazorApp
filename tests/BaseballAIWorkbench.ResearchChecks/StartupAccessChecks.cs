using Azure.Core;
using BaseballAIWorkbench.ApiService;
using Microsoft.Extensions.AI;
using OpenAI;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace BaseballAIWorkbench.ResearchChecks;

internal static class StartupAccessChecks
{
    private const string PrivateKey = "PRIVATE_ACCESS_FIXTURE_API_KEY";
    private const string PrivateToken = "PRIVATE_ACCESS_FIXTURE_BEARER_TOKEN";
    private const string PrivatePrompt = "PRIVATE_ACCESS_FIXTURE_REQUEST_BODY";
    private const string PrivateResponse = "PRIVATE_ACCESS_FIXTURE_RESPONSE_BODY";
    private const string PrivateEndpoint = "https://private-access-fixture.invalid/private-route";

    public static async Task RunAsync()
    {
        foreach (var authMode in new[] { "ApiKey", "ManagedIdentity" })
            await ConcurrentAcceptanceAsync(authMode);
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden })
            await RejectionAndRecoveryAsync(status);
        await TransportFailureAsync();
        await CancellationAsync();
        Console.WriteLine("PASS startup access: first real HTTP acceptance/failure only, recovery, concurrency, source location, cancellation, and private data exclusion.");
    }

    private static async Task ConcurrentAcceptanceAsync(string authMode)
    {
        var logger = new CapturingLogger();
        var allStarted = Check.Signal();
        using var handler = new RequestFixture(async (_, call, token) =>
        {
            if (call == 2) allStarted.TrySetResult();
            await allStarted.Task.WaitAsync(token);
            return Success();
        });
        using var http = new HttpClient(handler);
        var credential = new FixtureCredential();
        var options = Options(http, new StartupAccessPolicy(logger, authMode));
        var client = authMode == "ManagedIdentity"
            ? AzureOpenAIClientFactory.Create(PrivateEndpoint, credential, options)
            : AzureOpenAIClientFactory.Create(PrivateEndpoint, PrivateKey, options);
        Check.That(handler.Calls == 0 && credential.Calls == 0 && logger.Entries.IsEmpty,
            "Policy/client construction makes no access probe or token request and logs no verified access");
#pragma warning disable OPENAI001
        using var chat = client.GetResponsesClient().AsIChatClient("offline-access-deployment");
#pragma warning restore OPENAI001
        var results = await Task.WhenAll(SendAsync(chat), SendAsync(chat)).WaitAsync(TimeSpan.FromSeconds(10));
        Check.That(handler.Calls == 2 && results.All(result => result.Text == PrivateResponse),
            "Concurrent real model calls keep their response content and are not duplicated by diagnostics");
        var entry = logger.Entries.Single();
        Check.That(entry.Level == LogLevel.Information && Value(entry, "AccessStatus") == "HttpAccepted"
            && Value(entry, "StatusCode") == "200" && Value(entry, "AuthenticationMode") == authMode,
            "Exactly one HTTP acceptance identifies the configured authentication mode and response status");
        Check.That(entry.Event.Name == "StartupAccess" && Value(entry, "SourceFile") == "StartupAccessChecks.cs"
            && int.Parse(Value(entry, "SourceLine")) > 0, "Access observation includes its event and caller file/line");
        Check.That(authMode == "ManagedIdentity" ? credential.Calls is >= 1 && credential.Calls <= handler.Calls : credential.Calls == 0,
            "Diagnostics make no credential probes beyond authentication for the actual requests; concurrent SDK token acquisition may race");
        AssertPrivate(logger);
    }

    private static async Task RejectionAndRecoveryAsync(HttpStatusCode status)
    {
        var logger = new CapturingLogger();
        using var handler = new RequestFixture((_, call, _) => Task.FromResult(call <= 2 ? Rejected(status) : Success()));
        using var http = new HttpClient(handler);
        var client = AzureOpenAIClientFactory.Create(PrivateEndpoint, PrivateKey, Options(http, new StartupAccessPolicy(logger, "ApiKey")));
#pragma warning disable OPENAI001
        using var chat = client.GetResponsesClient().AsIChatClient("offline-access-deployment");
#pragma warning restore OPENAI001
        for (var call = 0; call < 2; call++)
        {
            try
            {
                await SendAsync(chat);
                throw new InvalidOperationException("Rejected model request unexpectedly succeeded.");
            }
            catch (ClientResultException error)
            {
                Check.That(error.Status == (int)status, "Original HTTP authentication/authorization failure remains visible to the caller");
            }
        }
        await SendAsync(chat);
        await SendAsync(chat);
        var entries = logger.Entries.ToArray();
        Check.That(handler.Calls == 4 && entries.Length == 2, "Failure and recovery each log once without repeating model calls");
        Check.That(entries[0].Level == LogLevel.Warning && Value(entries[0], "AccessStatus") == "HttpRejected"
            && Value(entries[0], "StatusCode") == ((int)status).ToString(), "First rejection records only the numeric HTTP status");
        Check.That(entries[1].Level == LogLevel.Information && Value(entries[1], "AccessStatus") == "HttpAccepted",
            "A later first successful request is still observable after an initial failure");
        AssertPrivate(logger);
    }

    private static async Task TransportFailureAsync()
    {
        var logger = new CapturingLogger();
        var privateFailure = new HttpRequestException(HttpRequestError.ConnectionError,
            $"{PrivateKey} Authorization: Bearer {PrivateToken} {PrivateEndpoint}", new IOException(PrivateResponse));
        using var handler = new RequestFixture((_, _, _) => throw privateFailure);
        using var http = new HttpClient(handler);
        var policy = new StartupAccessPolicy(logger, "ApiKey", @"C:\PRIVATE_SOURCE_DIRECTORY\Program.cs", 123);
        var client = AzureOpenAIClientFactory.Create(PrivateEndpoint, PrivateKey, Options(http, policy));
#pragma warning disable OPENAI001
        using var chat = client.GetResponsesClient().AsIChatClient("offline-access-deployment");
#pragma warning restore OPENAI001
        for (var call = 0; call < 2; call++)
        {
            Exception? observed = null;
            try { await SendAsync(chat); }
            catch (Exception error) { observed = error; }
            Check.That(observed is not null && ContainsException(observed, privateFailure),
                "Diagnostics preserve the original transport exception in the SDK exception chain");
        }
        var entry = logger.Entries.Single();
        Check.That(handler.Calls == 2 && entry.Level == LogLevel.Warning
            && Value(entry, "AccessStatus") == "RequestFailed"
            && Value(entry, "ErrorType") == nameof(HttpRequestException), "Only the first transport failure is logged, using its underlying type despite the SDK wrapper");
        Check.That(Value(entry, "StatusCode") == string.Empty && Value(entry, "SourceFile") == "Program.cs"
            && Value(entry, "SourceLine") == "123", "Absent HTTP status and a normalized caller location remain accurate");
        AssertPrivate(logger);
    }

    private static async Task CancellationAsync()
    {
        var logger = new CapturingLogger();
        var started = Check.Signal();
        using var handler = new RequestFixture(async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Success();
        });
        using var http = new HttpClient(handler);
        var client = AzureOpenAIClientFactory.Create(PrivateEndpoint, PrivateKey, Options(http, new StartupAccessPolicy(logger, "ApiKey")));
#pragma warning disable OPENAI001
        using var chat = client.GetResponsesClient().AsIChatClient("offline-access-deployment");
#pragma warning restore OPENAI001
        using var cancellation = new CancellationTokenSource();
        var pending = SendAsync(chat, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        try
        {
            await pending.WaitAsync(TimeSpan.FromSeconds(10));
            throw new InvalidOperationException("Canceled request unexpectedly succeeded.");
        }
        catch (OperationCanceledException)
        {
            Check.That(handler.Calls == 1 && logger.Entries.IsEmpty,
                "Cancellation propagates without retries or misleading authentication/access failures");
        }
    }

    private static OpenAIClientOptions Options(HttpClient client, StartupAccessPolicy policy)
    {
        var options = new OpenAIClientOptions
        {
            Transport = new HttpClientPipelineTransport(client),
            RetryPolicy = new ClientRetryPolicy(0)
        };
        options.AddPolicy(policy, PipelinePosition.PerCall);
        return options;
    }

    private static Task<ChatResponse> SendAsync(IChatClient client, CancellationToken cancellationToken = default) =>
        client.GetResponseAsync([new ChatMessage(ChatRole.User, PrivatePrompt)], cancellationToken: cancellationToken);

    private static HttpResponseMessage Success()
    {
        var response = ScriptedResponses.Message(PrivateResponse);
        response.Headers.TryAddWithoutValidation("x-private-fixture", PrivateToken);
        return response;
    }

    private static HttpResponseMessage Rejected(HttpStatusCode status) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            error = new { message = $"{PrivateKey} {PrivateResponse}", type = "authentication_error", code = "fixture_rejected" }
        }), Encoding.UTF8, "application/json")
    };

    private static string Value(LogEntry entry, string key) => entry.Properties.TryGetValue(key, out var value) ? value?.ToString() ?? string.Empty : string.Empty;

    private static bool ContainsException(Exception error, Exception expected) => ReferenceEquals(error, expected)
        || (error.InnerException is { } inner && ContainsException(inner, expected))
        || (error is AggregateException aggregate && aggregate.InnerExceptions.Any(item => ContainsException(item, expected)));

    private static void AssertPrivate(CapturingLogger logger)
    {
        Check.That(logger.Entries.All(entry => entry.Exception is null), "Logging never receives an exception object with private request details");
        var logged = string.Join("\n", logger.Entries.Select(entry => entry.Message + JsonSerializer.Serialize(entry.Properties)));
        foreach (var marker in new[] { PrivateKey, PrivateToken, PrivatePrompt, PrivateResponse, PrivateEndpoint,
            "private-access-fixture", "private-route", "PRIVATE_SOURCE_DIRECTORY", "Authorization", "api-key" })
            Check.That(!logged.Contains(marker, StringComparison.OrdinalIgnoreCase), "Access logs omit credentials, tokens, headers, bodies, endpoint URLs and absolute source paths");
        Check.That(!logged.Contains("RBAC", StringComparison.OrdinalIgnoreCase), "HTTP acceptance does not claim a particular RBAC role was verified");
    }

    private sealed class RequestFixture(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, Interlocked.Increment(ref _calls), cancellationToken);
    }

    private sealed class FixtureCredential : TokenCredential
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return new AccessToken(PrivateToken, DateTimeOffset.UtcNow.AddHours(1));
        }
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class CapturingLogger : ILogger
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(pair => pair.Key, pair => pair.Value)
                : new Dictionary<string, object?>();
            Entries.Enqueue(new LogEntry(logLevel, eventId, formatter(state, exception), properties, exception));
        }
    }

    private sealed record LogEntry(LogLevel Level, EventId Event, string Message, IReadOnlyDictionary<string, object?> Properties, Exception? Exception);
}
