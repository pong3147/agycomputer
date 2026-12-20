namespace ComputerUseServer;

public static class ComputerUseErrorCodes
{
    public const string InvalidArgument = "INVALID_ARGUMENT";
    public const string NoWindow = "NO_WINDOW";
    public const string NotFound = "NOT_FOUND";
    public const string Ambiguous = "AMBIGUOUS";
    public const string Stale = "STALE";
    public const string NotReady = "NOT_READY";
    public const string Blocked = "BLOCKED";
    public const string Unsupported = "UNSUPPORTED";
    public const string Timeout = "TIMEOUT";
    public const string Interrupted = "INTERRUPTED";
    public const string CaptureFailed = "CAPTURE_FAILED";
    public const string NativeError = "NATIVE_ERROR";
    public const string JsError = "JS_ERROR";
}

/// <summary>
/// Structured failure carrying a deterministic error code, operation name,
/// and side-effect outcome ("none" or "unknown") so callers and computer_js scripts
/// can branch or retry safely without fragile string parsing.
/// </summary>
public class ComputerUseException : InvalidOperationException
{
    public string Code { get; }
    public string Operation { get; }
    public string Outcome { get; }

    public ComputerUseException(
        string code,
        string operation,
        string outcome,
        string message,
        Exception? inner = null)
        : base(message, inner)
    {
        Code = string.IsNullOrWhiteSpace(code) ? ComputerUseErrorCodes.NativeError : code;
        Operation = string.IsNullOrWhiteSpace(operation) ? "unknown" : operation;
        Outcome = string.Equals(outcome, "unknown", StringComparison.OrdinalIgnoreCase) ? "unknown" : "none";
    }
}

public readonly record struct ComputerUseErrorInfo(
    string Code,
    string Message,
    string Operation,
    string Outcome);

public static class ComputerUseErrorClassifier
{
    public static ComputerUseErrorInfo Classify(Exception ex, string? fallbackOperation = null)
    {
        string op = string.IsNullOrWhiteSpace(fallbackOperation) ? "unknown" : fallbackOperation;

        if (ex is ComputerUseException cue)
        {
            return new ComputerUseErrorInfo(
                cue.Code,
                cue.Message,
                string.IsNullOrWhiteSpace(cue.Operation) || cue.Operation == "unknown" ? op : cue.Operation,
                cue.Outcome);
        }

        if (ex is OperationCanceledException)
        {
            string msg = string.IsNullOrWhiteSpace(ex.Message) ? "Request cancelled." : ex.Message;
            return new ComputerUseErrorInfo(ComputerUseErrorCodes.Interrupted, msg, op, "unknown");
        }

        if (ex is ArgumentException)
        {
            return new ComputerUseErrorInfo(ComputerUseErrorCodes.InvalidArgument, ex.Message, op, "none");
        }

        if (ex is SequenceExecutionException seqEx)
        {
            string outcome = seqEx.StepsExecuted > 0 ? "unknown" : "none";
            string code = seqEx.InnerException != null
                ? Classify(seqEx.InnerException, op).Code
                : ClassifyMessage(seqEx.Message);
            return new ComputerUseErrorInfo(code, seqEx.Message, op, outcome);
        }

        string classifiedCode = ClassifyMessage(ex.Message);
        string classifiedOutcome = classifiedCode is ComputerUseErrorCodes.Interrupted or ComputerUseErrorCodes.NativeError
            ? "unknown"
            : "none";
        return new ComputerUseErrorInfo(classifiedCode, ex.Message, op, classifiedOutcome);
    }

    internal static string ClassifyMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return ComputerUseErrorCodes.NativeError;

        string m = message;
        if (m.Contains("UIPI_ELEVATED_TARGET", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("Screen Curtain", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("occluded", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("blocked", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("desktop is currently locked", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("Refusing to send input", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerUseErrorCodes.Blocked;
        }

        if (m.Contains("Stale ", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("has expired", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("expired", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerUseErrorCodes.Stale;
        }

        if (m.Contains("ambiguous", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("multiple", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerUseErrorCodes.Ambiguous;
        }

        if (m.Contains("window", StringComparison.OrdinalIgnoreCase) &&
            (m.Contains("no longer exists", StringComparison.OrdinalIgnoreCase) ||
             m.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
             m.Contains("closed", StringComparison.OrdinalIgnoreCase) ||
             m.Contains("not found", StringComparison.OrdinalIgnoreCase)))
        {
            return ComputerUseErrorCodes.NoWindow;
        }

        if (m.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("No cached accessibility", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerUseErrorCodes.NotFound;
        }

        if (m.Contains("minimized", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("not responding", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("hung", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("truncated", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("is disabled", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("cannot be focused", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerUseErrorCodes.NotReady;
        }

        if (m.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("timeout", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerUseErrorCodes.Timeout;
        }

        if (m.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("not supported", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("does not support", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("read-only", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerUseErrorCodes.Unsupported;
        }

        if (m.Contains("capture failed", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("Failed to capture", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerUseErrorCodes.CaptureFailed;
        }

        if (m.Contains("cancel", StringComparison.OrdinalIgnoreCase) ||
            m.Contains("interrupt", StringComparison.OrdinalIgnoreCase))
        {
            return ComputerUseErrorCodes.Interrupted;
        }

        return ComputerUseErrorCodes.NativeError;
    }
}
