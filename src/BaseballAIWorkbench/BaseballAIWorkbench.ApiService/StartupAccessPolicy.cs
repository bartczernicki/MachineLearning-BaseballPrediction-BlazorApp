using System.ClientModel;
using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;

namespace BaseballAIWorkbench.ApiService;

/// <summary>
/// Observes existing model requests without probing access or changing request behavior.
/// Acceptance confirms an HTTP response, not a particular role assignment or model result.
/// </summary>
internal sealed class StartupAccessPolicy : PipelinePolicy
{
    private static readonly EventId AccessEvent = new(4100, "StartupAccess");
    private readonly ILogger _logger;
    private readonly string _authMode;
    private readonly string _sourceFile;
    private readonly int _sourceLine;
    private int _reportedAcceptance;
    private int _reportedFailure;

    internal StartupAccessPolicy(ILogger logger, string authMode,
        [CallerFilePath] string sourceFile = "", [CallerLineNumber] int sourceLine = 0)
    {
        _logger = logger;
        _authMode = authMode is "ApiKey" or "ManagedIdentity" ? authMode : "Unknown";
        _sourceFile = Path.GetFileName(sourceFile.Replace('\\', '/'));
        _sourceLine = sourceLine;
    }

    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        try
        {
            ProcessNext(message, pipeline, currentIndex);
        }
        catch (Exception error) when (error is not OperationCanceledException && !message.CancellationToken.IsCancellationRequested)
        {
            ReportFailure(message.Response?.Status, "RequestFailed", FailureType(error));
            throw;
        }

        ObserveResponse(message);
    }

    public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        try
        {
            await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException && !message.CancellationToken.IsCancellationRequested)
        {
            ReportFailure(message.Response?.Status, "RequestFailed", FailureType(error));
            throw;
        }

        ObserveResponse(message);
    }

    private void ObserveResponse(PipelineMessage message)
    {
        if (message.CancellationToken.IsCancellationRequested || message.Response is not { } response)
        {
            return;
        }

        if (response.Status is >= 200 and < 300)
        {
            if (Interlocked.CompareExchange(ref _reportedAcceptance, 1, 0) == 0)
            {
                WriteObservation(LogLevel.Information, response.Status, "HttpAccepted", null);
            }
        }
        else
        {
            ReportFailure(response.Status, "HttpRejected", null);
        }
    }

    private void ReportFailure(int? status, string outcome, string? errorType)
    {
        if (Interlocked.CompareExchange(ref _reportedFailure, 1, 0) == 0)
        {
            WriteObservation(LogLevel.Warning, status, outcome, errorType);
        }
    }

    private static string FailureType(Exception error)
    {
        // The SDK transport wraps HTTP exceptions. Preserve the useful transport type
        // without logging the wrapper's message or changing the exception sent to callers.
        return error is ClientResultException { InnerException: HttpRequestException transportError }
            ? transportError.GetType().Name
            : error.GetType().Name;
    }

    private void WriteObservation(LogLevel level, int? status, string outcome, string? errorType)
    {
        try
        {
            // Do not inspect the URI, headers, body, credential, or exception message.
            _logger.Log(level, AccessEvent,
                "STARTUP [apiservice] OpenAI access observation: Service={Service} Auth={AuthenticationMode} Outcome={AccessStatus} HTTP={StatusCode} Error={ErrorType} Source={SourceFile}:{SourceLine}.",
                "AzureOpenAI", _authMode, outcome, status, errorType, _sourceFile, _sourceLine);
        }
        catch
        {
            // Diagnostics must not replace an SDK response, transport failure, or cancellation.
        }
    }
}
