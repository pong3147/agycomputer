using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ComputerUseServer;

public sealed class JsEvalResult
{
    public bool Ok { get; set; }
    public bool Cancelled { get; set; }
    public string Output { get; set; } = "";
    public string? Value { get; set; }
    public string? Error { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorOperation { get; set; }
    public string? ErrorOutcome { get; set; }
    public List<string> ImagePaths { get; set; } = new();
    public bool OutputTruncated { get; set; }
    public bool ValueTruncated { get; set; }
    public List<string> Warnings { get; set; } = new();
}

/// <summary>
/// Manages a persistent Node.js JavaScript REPL worker (ChatGPT node_repl / cua_repl pattern)
/// with OS/runtime permission isolation, VM realm hardening, Win32 Job Object lifecycle control,
/// strict emit_image containment, and live RPC bindings into ComputerUseService (globalThis.sky).
/// </summary>
public sealed class JsReplHost : IDisposable
{
    internal const int MaxEmittedImagesPerEval = 6;
    internal const long MaxEmitImageBytes = 10L * 1024 * 1024;
    internal const int MaxOutputCharsPerEval = 16_000;
    internal const int MaxReturnValueCharsPerEval = 12_000;
    internal const int MaxReadPixelPoints = 4096;
    private const int MaxBufferedOutputChars = 256_000;
    private const int MaxStderrTailLines = 100;
    private const int MaxStderrLineChars = 2048;
    private const int MaxKnownScreenshotPaths = SessionState.MaxCachedScreenshots * 2;

    private readonly ComputerUseService _svc;
    private readonly string _workerPath;
    private readonly SemaphoreSlim _evalLock = new(1, 1);
    private readonly SemaphoreSlim _stdinLock = new(1, 1);
    private readonly SemaphoreSlim _rpcDispatchLock = new(1, 1);
    private readonly object _stderrLock = new();
    private readonly Queue<string> _stderrTail = new();
    private readonly object _knownPathsLock = new();
    private readonly Dictionary<string, string> _knownScreenshotPaths = new(StringComparer.Ordinal);
    private readonly Queue<string> _knownScreenshotOrder = new();

    private Process? _proc;
    private IntPtr _jobHandle = IntPtr.Zero;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private int _evalSeq;
    private int _disposed;

    private static readonly SemaphoreSlim NodeProbeLock = new(1, 1);
    private static volatile NodePermissionConfig? _cachedNodeConfig;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    private sealed record NodePermissionConfig(
        string NodePath,
        string VersionString,
        int Major,
        int Minor,
        string PermissionFlag,
        bool SupportsAllowNet);

    private static class JobObjectNative
    {
        internal const int JobObjectExtendedLimitInformation = 9;
        internal const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

        [StructLayout(LayoutKind.Sequential)]
        internal struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool SetInformationJobObject(
            IntPtr hJob,
            int infoType,
            ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo,
            uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool CloseHandle(IntPtr hObject);
    }

    public JsReplHost(ComputerUseService svc) : this(svc, null)
    {
    }

    internal JsReplHost(ComputerUseService svc, string? workerPathOverride)
    {
        _svc = svc;
        if (!string.IsNullOrWhiteSpace(workerPathOverride))
        {
            _workerPath = Path.GetFullPath(workerPathOverride);
        }
        else
        {
            string exeDir = AppContext.BaseDirectory;
            string candidate1 = Path.GetFullPath(Path.Combine(exeDir, "..", "repl", "worker.mjs"));
            string candidate2 = Path.GetFullPath(Path.Combine(exeDir, "repl", "worker.mjs"));
            if (File.Exists(candidate1))
            {
                _workerPath = candidate1;
            }
            else if (File.Exists(candidate2))
            {
                _workerPath = candidate2;
            }
            else
            {
                string? found = null;
                var dir = new DirectoryInfo(exeDir);
                for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
                {
                    string probe = Path.Combine(dir.FullName, "repl", "worker.mjs");
                    if (File.Exists(probe))
                    {
                        found = probe;
                        break;
                    }
                }
                _workerPath = found ?? candidate1;
            }
        }
    }

    internal static string GetPermissionFlagForNodeVersion(int major, int minor)
    {
        if (major >= 24 || (major == 23 && minor >= 5) || (major == 22 && minor >= 13))
            return "--permission";
        if (major >= 20)
            return "--experimental-permission";
        throw new InvalidOperationException(
            $"Node.js 20+ is required for hardened computer_js execution (detected v{major}.{minor}).");
    }

    internal static bool TryParseNodeVersion(string? rawVersion, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        if (string.IsNullOrWhiteSpace(rawVersion)) return false;

        string trimmed = rawVersion.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..];

        string[] parts = trimmed.Split('.');
        if (parts.Length < 2) return false;
        return int.TryParse(parts[0], out major) && int.TryParse(parts[1], out minor);
    }

    internal static string ResolveNodeExecutablePath(
        string? envOverride = null,
        string? pathEnv = null,
        bool allowWellKnownFallback = true)
    {
        string? explicitPath = envOverride ?? Environment.GetEnvironmentVariable("COMPUTER_JS_NODE");
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            string trimmed = explicitPath.Trim().Trim('"');
            if (trimmed.Contains('\0'))
                throw new InvalidOperationException("COMPUTER_JS_NODE contains a NUL character.");
            if (IsUncOrDevicePath(trimmed))
                throw new InvalidOperationException("COMPUTER_JS_NODE must be a local drive path, not a UNC or device path.");
            if (!IsDriveRootedLocalPath(trimmed))
                throw new InvalidOperationException("COMPUTER_JS_NODE must be an absolute local path to node.exe.");
            if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("COMPUTER_JS_NODE must point to a .exe executable.");

            string fullExplicit = Path.GetFullPath(trimmed);
            if (!File.Exists(fullExplicit))
                throw new FileNotFoundException($"COMPUTER_JS_NODE executable not found at '{fullExplicit}'.", fullExplicit);
            return fullExplicit;
        }

        string? rawPath = pathEnv ?? Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(rawPath))
        {
            foreach (string rawEntry in rawPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string dir = rawEntry.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(dir)) continue;
                if (dir.Contains('\0')) continue;
                // Strictly skip relative PATH entries ('.', '.\', etc.) and UNC/device paths to prevent CWD hijacking.
                if (IsUncOrDevicePath(dir) || !IsDriveRootedLocalPath(dir)) continue;

                try
                {
                    string candidate = Path.GetFullPath(Path.Combine(dir, "node.exe"));
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch { }
            }
        }

        if (allowWellKnownFallback)
        {
            string?[] wellKnownRoots =
            {
                Environment.GetEnvironmentVariable("ProgramFiles"),
                Environment.GetEnvironmentVariable("ProgramFiles(x86)")
            };
            foreach (string? root in wellKnownRoots)
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                try
                {
                    string candidate = Path.GetFullPath(Path.Combine(root, "nodejs", "node.exe"));
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch { }
            }
        }

        throw new InvalidOperationException(
            "Node.js executable ('node.exe') was not found on PATH. Install Node.js 20+ or set COMPUTER_JS_NODE to the full path of node.exe.");
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunNodeProbeAsync(
        string nodePath,
        string argument,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = nodePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(argument);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start Node.js executable ('{nodePath}') while probing permissions.");

        using var timeoutCts = new CancellationTokenSource(5000);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, ct);

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(linkedCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(linkedCts.Token);

        try
        {
            await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            return (proc.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
            if (ct.IsCancellationRequested) throw;
            throw new InvalidOperationException($"Timed out probing 'node {argument}'.");
        }
    }

    private static async Task<NodePermissionConfig> GetNodePermissionConfigAsync(CancellationToken ct)
    {
        string nodePath = ResolveNodeExecutablePath();
        var cached = _cachedNodeConfig;
        if (cached != null && string.Equals(cached.NodePath, nodePath, StringComparison.OrdinalIgnoreCase))
            return cached;

        await NodeProbeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            cached = _cachedNodeConfig;
            if (cached != null && string.Equals(cached.NodePath, nodePath, StringComparison.OrdinalIgnoreCase))
                return cached;

            var (verExit, verOut, verErr) = await RunNodeProbeAsync(nodePath, "-v", ct).ConfigureAwait(false);
            if (verExit != 0 || !TryParseNodeVersion(verOut, out int major, out int minor))
            {
                throw new InvalidOperationException(
                    $"Failed to detect Node.js version (exit={verExit}, stdout='{Truncate(verOut, 120)}', stderr='{Truncate(verErr, 200)}').");
            }

            string permissionFlag = GetPermissionFlagForNodeVersion(major, minor);
            bool supportsAllowNet = false;
            try
            {
                var (helpExit, helpOut, _) = await RunNodeProbeAsync(nodePath, "--help", ct).ConfigureAwait(false);
                if (helpExit == 0 && helpOut.Contains("--allow-net", StringComparison.Ordinal))
                    supportsAllowNet = true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                supportsAllowNet = false;
            }

            var config = new NodePermissionConfig(nodePath, verOut.Trim(), major, minor, permissionFlag, supportsAllowNet);
            _cachedNodeConfig = config;
            return config;
        }
        finally
        {
            NodeProbeLock.Release();
        }
    }

    private static IntPtr TryAttachToKillOnCloseJob(Process proc)
    {
        IntPtr job = IntPtr.Zero;
        try
        {
            job = JobObjectNative.CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;

            var info = new JobObjectNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JobObjectNative.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            uint len = (uint)Marshal.SizeOf<JobObjectNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();

            if (!JobObjectNative.SetInformationJobObject(
                    job,
                    JobObjectNative.JobObjectExtendedLimitInformation,
                    ref info,
                    len))
            {
                JobObjectNative.CloseHandle(job);
                return IntPtr.Zero;
            }

            if (!JobObjectNative.AssignProcessToJobObject(job, proc.Handle))
            {
                JobObjectNative.CloseHandle(job);
                return IntPtr.Zero;
            }

            return job;
        }
        catch
        {
            if (job != IntPtr.Zero)
            {
                try { JobObjectNative.CloseHandle(job); } catch { }
            }
            return IntPtr.Zero;
        }
    }

    private void AppendStderrLine(string line)
    {
        string capped = line.Length > MaxStderrLineChars
            ? line[..MaxStderrLineChars] + "..."
            : line;
        lock (_stderrLock)
        {
            _stderrTail.Enqueue(capped);
            while (_stderrTail.Count > MaxStderrTailLines)
                _stderrTail.Dequeue();
        }
    }

    private string GetStderrTail()
    {
        lock (_stderrLock)
        {
            return _stderrTail.Count == 0 ? "" : string.Join("\n", _stderrTail);
        }
    }

    private void ClearStderrTail()
    {
        lock (_stderrLock)
        {
            _stderrTail.Clear();
        }
    }

    private void RecordScreenshotInfo(ScreenshotInfo? info)
    {
        if (info == null || string.IsNullOrWhiteSpace(info.Id) || string.IsNullOrWhiteSpace(info.Path))
            return;

        string normalizedPath;
        try
        {
            normalizedPath = Path.GetFullPath(info.Path);
        }
        catch
        {
            return;
        }

        lock (_knownPathsLock)
        {
            _knownScreenshotPaths[info.Id] = normalizedPath;
            _knownScreenshotOrder.Enqueue(info.Id);
            while (_knownScreenshotOrder.Count > MaxKnownScreenshotPaths)
            {
                string oldest = _knownScreenshotOrder.Dequeue();
                _knownScreenshotPaths.Remove(oldest);
            }
        }
    }

    private void RecordScreenshots(IEnumerable<ScreenshotInfo>? screenshots)
    {
        if (screenshots == null) return;
        foreach (var ss in screenshots)
            RecordScreenshotInfo(ss);
    }

    private bool TryGetKnownScreenshotPath(string screenshotId, out string? path)
    {
        lock (_knownPathsLock)
        {
            return _knownScreenshotPaths.TryGetValue(screenshotId, out path);
        }
    }

    private void ClearKnownScreenshotPaths()
    {
        lock (_knownPathsLock)
        {
            _knownScreenshotPaths.Clear();
            _knownScreenshotOrder.Clear();
        }
    }

    private async Task EnsureStartedAsync(CancellationToken ct)
    {
        if (_proc != null && !_proc.HasExited) return;

        if (!File.Exists(_workerPath))
            throw new FileNotFoundException($"JS REPL worker script not found at '{_workerPath}'.");

        var nodeConfig = await GetNodePermissionConfigAsync(ct).ConfigureAwait(false);
        string replDir = Path.GetDirectoryName(_workerPath)
            ?? throw new InvalidOperationException($"Unable to determine directory for JS REPL worker '{_workerPath}'.");

        ClearStderrTail();

        var psi = new ProcessStartInfo
        {
            FileName = nodeConfig.NodePath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };

        // Layer 1 defense-in-depth: Node OS/runtime permission model + V8 codegen lock + VM module callback.
        // Grant ONLY read access to the exact worker directory; deny fs-write, child-process,
        // worker-threads, FFI, addons, WASI, and inspector.
        // --experimental-vm-modules is required so vm.Script's importModuleDynamically callback
        // intercepts dynamic import() with a VM-realm TypeError instead of leaking a host-realm error.
        // Note: runtime-level network blocking (--allow-net) requires Node 25+; on Node 20-24,
        // fetch is omitted at the VM context guardrail layer unless COMPUTER_JS_ALLOW_FETCH=1.
        psi.ArgumentList.Add(nodeConfig.PermissionFlag);
        psi.ArgumentList.Add($"--allow-fs-read={replDir}");
        psi.ArgumentList.Add("--disallow-code-generation-from-strings");
        psi.ArgumentList.Add("--experimental-vm-modules");
        if (nodeConfig.SupportsAllowNet &&
            string.Equals(Environment.GetEnvironmentVariable("COMPUTER_JS_ALLOW_FETCH"), "1", StringComparison.Ordinal))
        {
            psi.ArgumentList.Add("--allow-net");
        }
        psi.ArgumentList.Add(_workerPath);

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Node.js worker process.");
        _jobHandle = TryAttachToKillOnCloseJob(_proc);

        _proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null) AppendStderrLine(e.Data);
        };
        _proc.BeginErrorReadLine();

        _stdin = _proc.StandardInput;
        _stdout = _proc.StandardOutput;

        using var startTimeoutCts = new CancellationTokenSource(10000);
        using var linkedStartCts = CancellationTokenSource.CreateLinkedTokenSource(startTimeoutCts.Token, ct);

        string? readyLine;
        try
        {
            readyLine = await _stdout.ReadLineAsync(linkedStartCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            string err = GetStderrTail();
            Reset();
            if (ct.IsCancellationRequested) throw;
            throw new InvalidOperationException($"Node.js JS REPL timed out waiting for ready banner. {err}".Trim());
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            string err = GetStderrTail();
            Reset();
            throw new InvalidOperationException($"Node.js JS REPL stdout failed during startup: {ex.Message}. {err}".Trim());
        }

        if (readyLine == null)
        {
            string err = GetStderrTail();
            Reset();
            throw new InvalidOperationException($"Node.js JS REPL failed to initialize: {err}".Trim());
        }

        if (!IsValidReadyBanner(readyLine))
        {
            string err = GetStderrTail();
            Reset();
            throw new InvalidOperationException(
                $"Node.js JS REPL emitted invalid startup banner '{Truncate(readyLine, 200)}'. {err}".Trim());
        }
    }

    internal static bool IsValidReadyBanner(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        try
        {
            if (JsonNode.Parse(line) is not JsonObject obj) return false;
            return string.Equals(TryGetString(obj, "type"), "ready", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public void Reset()
    {
        try
        {
            if (_proc != null && !_proc.HasExited)
                _proc.Kill(entireProcessTree: true);
        }
        catch { }

        if (_jobHandle != IntPtr.Zero)
        {
            try { JobObjectNative.CloseHandle(_jobHandle); } catch { }
            _jobHandle = IntPtr.Zero;
        }

        try { _proc?.Dispose(); } catch { }
        _proc = null;
        _stdin = null;
        _stdout = null;
        ClearStderrTail();
        ClearKnownScreenshotPaths();
    }

    public async Task<JsEvalResult> EvalAsync(string code, int timeoutMs = 30000, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        bool lockAcquired = false;
        await _evalLock.WaitAsync(ct).ConfigureAwait(false);
        lockAcquired = true;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await EnsureStartedAsync(ct).ConfigureAwait(false);
            int evalId = Interlocked.Increment(ref _evalSeq);
            var outputs = new List<string>();
            var imagePaths = new List<string>();
            int bufferedWriteChars = 0;
            int droppedWriteChars = 0;

            JsEvalResult BuildEvalResult(
                bool ok,
                string? rawValue,
                string? error,
                bool cancelled = false,
                string? errorCode = null,
                string? errorOperation = null,
                string? errorOutcome = null)
            {
                string joined = string.Join("\n", outputs);
                string cappedOutput = CapTextWithHeadTail(
                    joined,
                    MaxOutputCharsPerEval,
                    out bool outTrunc,
                    out int outOmitted,
                    droppedWriteChars);

                string? cappedValue = rawValue;
                bool valTrunc = false;
                int valOmitted = 0;
                if (rawValue != null)
                {
                    cappedValue = CapTextWithHeadTail(
                        rawValue,
                        MaxReturnValueCharsPerEval,
                        out valTrunc,
                        out valOmitted);
                }

                var warnings = new List<string>();
                if (outTrunc)
                {
                    warnings.Add(
                        $"JS output was truncated to {MaxOutputCharsPerEval} chars ({outOmitted} chars omitted). Print only essential fields.");
                }
                if (valTrunc)
                {
                    warnings.Add(
                        $"JS return value was truncated to {MaxReturnValueCharsPerEval} chars ({valOmitted} chars omitted).");
                }

                return new JsEvalResult
                {
                    Ok = ok,
                    Cancelled = cancelled,
                    Output = cappedOutput,
                    Value = cappedValue,
                    Error = error,
                    ErrorCode = errorCode,
                    ErrorOperation = errorOperation,
                    ErrorOutcome = errorOutcome,
                    ImagePaths = imagePaths,
                    OutputTruncated = outTrunc,
                    ValueTruncated = valTrunc,
                    Warnings = warnings
                };
            }

            int clampedTimeoutMs = Math.Clamp(timeoutMs, 1000, 120000);
            using var timeoutCts = new CancellationTokenSource(clampedTimeoutMs);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, ct);
            using var rpcCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);

            var evalPayload = new JsonObject
            {
                ["type"] = "eval",
                ["id"] = evalId,
                ["code"] = code
            };

            try
            {
                await WriteStdinLineAsync(evalPayload.ToJsonString(JsonOpts), linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Reset();
                bool userCancelled = ct.IsCancellationRequested;
                return BuildEvalResult(
                    ok: false,
                    rawValue: null,
                    error: userCancelled
                        ? "JS cell cancelled while sending eval request. Worker was reset cleanly."
                        : $"JS cell timed out after {clampedTimeoutMs}ms while sending eval request. Worker was reset cleanly.",
                    cancelled: userCancelled,
                    errorCode: userCancelled ? ComputerUseErrorCodes.Interrupted : ComputerUseErrorCodes.Timeout,
                    errorOperation: "computer_js",
                    errorOutcome: "unknown");
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                string stderr = GetStderrTail();
                Reset();
                return BuildEvalResult(
                    ok: false,
                    rawValue: null,
                    error: $"JS REPL worker stdin failed: {ex.Message}. {stderr}".Trim());
            }

            var inFlightRpcs = new List<Task>();
            string? rpcFatalError = null;

            try
            {
                while (true)
                {
                    if (Volatile.Read(ref rpcFatalError) != null)
                    {
                        Reset();
                        return BuildEvalResult(ok: false, rawValue: null, error: rpcFatalError);
                    }

                    string? line;
                    try
                    {
                        line = await _stdout!.ReadLineAsync(rpcCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        Reset();
                        if (Volatile.Read(ref rpcFatalError) != null)
                            return BuildEvalResult(ok: false, rawValue: null, error: rpcFatalError);
                        bool userCancelled = ct.IsCancellationRequested;
                        return BuildEvalResult(
                            ok: false,
                            rawValue: null,
                            error: userCancelled
                                ? "JS cell cancelled. Worker was reset cleanly."
                                : $"JS cell timed out after {clampedTimeoutMs}ms. Worker was reset cleanly.",
                            cancelled: userCancelled,
                            errorCode: userCancelled ? ComputerUseErrorCodes.Interrupted : ComputerUseErrorCodes.Timeout,
                            errorOperation: "computer_js",
                            errorOutcome: "unknown");
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        string stderr = GetStderrTail();
                        Reset();
                        return BuildEvalResult(
                            ok: false,
                            rawValue: null,
                            error: $"JS REPL worker stdout failed: {ex.Message}. {stderr}".Trim());
                    }

                    if (line == null)
                    {
                        string stderr = GetStderrTail();
                        Reset();
                        return BuildEvalResult(
                            ok: false,
                            rawValue: null,
                            error: $"JS REPL worker exited unexpectedly. {stderr}".Trim());
                    }

                    JsonObject? msgObj;
                    try
                    {
                        msgObj = JsonNode.Parse(line) as JsonObject;
                    }
                    catch
                    {
                        continue;
                    }
                    if (msgObj == null) continue;

                    string? type = TryGetString(msgObj, "type");
                    if (type == "write")
                    {
                        string txt = TryGetString(msgObj, "text") ?? "";
                        if (bufferedWriteChars < MaxBufferedOutputChars)
                        {
                            int remaining = MaxBufferedOutputChars - bufferedWriteChars;
                            if (txt.Length <= remaining)
                            {
                                outputs.Add(txt);
                                bufferedWriteChars += txt.Length + 1;
                            }
                            else
                            {
                                outputs.Add(txt[..remaining]);
                                bufferedWriteChars = MaxBufferedOutputChars;
                                droppedWriteChars += txt.Length - remaining;
                            }
                        }
                        else
                        {
                            droppedWriteChars += txt.Length + 1;
                        }
                    }
                    else if (type == "emit_image")
                    {
                        TryProcessEmitImage(msgObj, imagePaths, outputs);
                    }
                    else if (type == "rpc")
                    {
                        int reqId = TryGetInt(msgObj, "reqId") ?? 0;
                        string method = TryGetString(msgObj, "method") ?? "";
                        JsonNode? argsNode = null;
                        msgObj.TryGetPropertyValue("args", out argsNode);

                        // Dispatch RPC off the stdout-reader loop so background worker writes cannot deadlock the pipe.
                        var rpcTask = Task.Run(async () =>
                        {
                            bool rpcLockHeld = false;
                            try
                            {
                                await _rpcDispatchLock.WaitAsync(rpcCts.Token).ConfigureAwait(false);
                                rpcLockHeld = true;

                                if (argsNode == null)
                                {
                                    await HandleRpcAsync(reqId, method, new JsonObject(), rpcCts.Token).ConfigureAwait(false);
                                }
                                else if (argsNode is JsonObject rpcArgs)
                                {
                                    await HandleRpcAsync(reqId, method, rpcArgs, rpcCts.Token).ConfigureAwait(false);
                                }
                                else
                                {
                                    await SendRpcErrorAsync(
                                        reqId,
                                        $"Invalid RPC args for '{method}': expected a JSON object.",
                                        rpcCts.Token).ConfigureAwait(false);
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                // Handled by outer timeout/cancellation loop.
                            }
                            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                            {
                                string stderr = GetStderrTail();
                                Interlocked.CompareExchange(
                                    ref rpcFatalError,
                                    $"JS REPL worker IPC failed during RPC '{method}': {ex.Message}. {stderr}".Trim(),
                                    null);
                                try { rpcCts.Cancel(); } catch { }
                            }
                            finally
                            {
                                if (rpcLockHeld)
                                {
                                    try { _rpcDispatchLock.Release(); } catch (ObjectDisposedException) { }
                                }
                            }
                        });
                        inFlightRpcs.Add(rpcTask);
                    }
                    else if (type == "eval_result")
                    {
                        int? returnedIntId = TryGetInt(msgObj, "id");
                        string? returnedIdStr = returnedIntId?.ToString() ?? TryGetString(msgObj, "id");
                        if (!string.Equals(returnedIdStr, evalId.ToString(), StringComparison.Ordinal))
                        {
                            if (returnedIntId.HasValue && returnedIntId.Value < evalId)
                                continue;

                            Reset();
                            return BuildEvalResult(
                                ok: false,
                                rawValue: null,
                                error: $"JS REPL protocol desync: expected eval_result id {evalId}, received '{returnedIdStr ?? "null"}'. Worker was reset cleanly.");
                        }

                        bool ok = TryGetBool(msgObj, "ok") ?? false;
                        bool fatal = TryGetBool(msgObj, "fatal") ?? false;
                        var result = BuildEvalResult(
                            ok: ok,
                            rawValue: TryGetString(msgObj, "value"),
                            error: TryGetString(msgObj, "error"),
                            errorCode: TryGetString(msgObj, "errorCode"),
                            errorOperation: TryGetString(msgObj, "errorOperation"),
                            errorOutcome: TryGetString(msgObj, "errorOutcome"));
                        if (fatal)
                        {
                            Reset();
                        }
                        return result;
                    }
                }
            }
            finally
            {
                try { rpcCts.Cancel(); } catch { }
                if (inFlightRpcs.Count > 0)
                {
                    try
                    {
                        await Task.WhenAll(inFlightRpcs).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                    }
                    catch { }
                }
            }
        }
        finally
        {
            if (lockAcquired)
            {
                try { _evalLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void TryProcessEmitImage(JsonObject msgObj, List<string> imagePaths, List<string> outputs)
    {
        string? rawPath = TryGetString(msgObj, "path")?.Trim();
        string? rawScreenshotId = (TryGetString(msgObj, "screenshot_id") ?? TryGetString(msgObj, "screenshotId"))?.Trim();

        if (string.IsNullOrEmpty(rawPath) && string.IsNullOrEmpty(rawScreenshotId))
            return;

        string allowedDirPrefix = NormalizeDirectoryPrefix(ScreenCapture.TempDir);
        string? candidateId = !string.IsNullOrEmpty(rawScreenshotId)
            ? rawScreenshotId
            : (IsBareScreenshotId(rawPath) ? rawPath : null);

        string? validatedPath = null;
        string? rejectReason = null;

        CachedScreenshot? registered = !string.IsNullOrEmpty(candidateId)
            ? _svc.State.GetScreenshot(candidateId)
            : null;

        if (registered != null)
        {
            string? resolved = ResolveRegisteredScreenshotPath(registered, allowedDirPrefix, out bool insideTempDir);
            if (resolved == null)
            {
                rejectReason = $"Registered screenshot_id '{registered.Id}' has no accessible image file on disk.";
            }
            else if (!ValidateLocalImageFile(
                         resolved,
                         insideTempDir ? allowedDirPrefix : null,
                         out validatedPath,
                         out rejectReason))
            {
                validatedPath = null;
            }
        }
        else if (!string.IsNullOrEmpty(rawPath))
        {
            if (!ValidateLocalImageFile(rawPath, allowedDirPrefix, out validatedPath, out rejectReason))
                validatedPath = null;
        }
        else
        {
            rejectReason = $"Rejected unregistered screenshot_id '{rawScreenshotId}'.";
        }

        if (validatedPath == null)
        {
            outputs.Add($"[emitImage warning] {rejectReason ?? "Rejected invalid image target."}");
            return;
        }

        if (imagePaths.Any(existing => string.Equals(existing, validatedPath, StringComparison.OrdinalIgnoreCase)))
            return;

        if (imagePaths.Count >= MaxEmittedImagesPerEval)
        {
            outputs.Add(
                $"[emitImage warning] Maximum of {MaxEmittedImagesPerEval} emitted images per computer_js call reached; skipped '{Path.GetFileName(validatedPath)}'.");
            return;
        }

        imagePaths.Add(validatedPath);
    }

    private string? ResolveRegisteredScreenshotPath(
        CachedScreenshot registered,
        string allowedTempDirPrefix,
        out bool insideTempDir)
    {
        insideTempDir = true;

        // 1. Check SessionState's recorded FilePath if available.
        if (!string.IsNullOrWhiteSpace(registered.FilePath) &&
            !IsUncOrDevicePath(registered.FilePath))
        {
            try
            {
                string full = Path.GetFullPath(registered.FilePath);
                if (!IsUncOrDevicePath(full) && File.Exists(full))
                {
                    insideTempDir = full.StartsWith(allowedTempDirPrefix, StringComparison.OrdinalIgnoreCase);
                    return full;
                }
            }
            catch { }
        }

        // 2. Look up standard temp capture naming inside ScreenCapture.TempDir.
        if (IsBareScreenshotId(registered.Id))
        {
            string[] exts = [".png", ".jpg", ".jpeg"];
            foreach (string ext in exts)
            {
                string candidate = Path.Combine(allowedTempDirPrefix, registered.Id + ext);
                if (File.Exists(candidate))
                {
                    insideTempDir = true;
                    return candidate;
                }
            }
        }

        // 3. Fallback to trusted path recorded directly from our own sky.* RPC return values.
        if (TryGetKnownScreenshotPath(registered.Id, out string? knownPath) &&
            !string.IsNullOrWhiteSpace(knownPath) &&
            !IsUncOrDevicePath(knownPath) &&
            File.Exists(knownPath))
        {
            insideTempDir = knownPath.StartsWith(allowedTempDirPrefix, StringComparison.OrdinalIgnoreCase);
            return knownPath;
        }

        // 4. Lazy materialization for in-memory (persistToDisk: false) captures when emitImage() is actually called.
        if (registered.EncodedBytes != null && registered.EncodedBytes.Length > 0 && IsBareScreenshotId(registered.Id))
        {
            try
            {
                string ext = string.Equals(registered.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : ".png";
                string candidate = !string.IsNullOrWhiteSpace(registered.PendingFilePath) &&
                                   !IsUncOrDevicePath(registered.PendingFilePath)
                    ? Path.GetFullPath(registered.PendingFilePath)
                    : Path.Combine(allowedTempDirPrefix, registered.Id + ext);
                if (candidate.StartsWith(allowedTempDirPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string? dir = Path.GetDirectoryName(candidate);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllBytes(candidate, registered.EncodedBytes);
                    registered.FilePath = candidate;
                    registered.PendingFilePath = null;
                    registered.EncodedBytes = null;
                    insideTempDir = true;
                    return candidate;
                }
            }
            catch { }
        }

        return null;
    }

    internal static bool ValidateLocalImageFile(
        string? rawPath,
        string? requiredParentDirWithTrailingSep,
        out string? fullPath,
        out string? error)
    {
        fullPath = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Rejected empty image path.";
            return false;
        }

        string trimmed = rawPath.Trim();
        if (trimmed.Contains('\0'))
        {
            error = "Rejected image path containing NUL character.";
            return false;
        }

        // Reject UNC / SMB / Windows device paths BEFORE any filesystem access (prevents SMB Net-NTLMv2 leaks).
        if (IsUncOrDevicePath(trimmed))
        {
            error = "Rejected UNC or device image path.";
            return false;
        }

        if (!IsDriveRootedLocalPath(trimmed))
        {
            error = "Rejected image path: must be a registered screenshot_id or an absolute local path inside the temp capture directory.";
            return false;
        }

        string canonical;
        try
        {
            canonical = Path.GetFullPath(trimmed);
        }
        catch (Exception ex)
        {
            error = $"Rejected invalid image path: {ex.Message}";
            return false;
        }

        if (IsUncOrDevicePath(canonical) || canonical.IndexOf(':', 2) >= 0)
        {
            error = "Rejected UNC, device, or alternate-stream image path.";
            return false;
        }

        if (!string.IsNullOrEmpty(requiredParentDirWithTrailingSep))
        {
            string normalizedParent = NormalizeDirectoryPrefix(requiredParentDirWithTrailingSep);
            if (!canonical.StartsWith(normalizedParent, StringComparison.OrdinalIgnoreCase))
            {
                error = "Rejected image path outside the server temp capture directory.";
                return false;
            }
        }

        if (!File.Exists(canonical))
        {
            error = $"Rejected image path: file not found ('{Path.GetFileName(canonical)}').";
            return false;
        }

        try
        {
            if (HasReparsePoint(canonical, requiredParentDirWithTrailingSep))
            {
                error = "Rejected image path: symlinks and reparse points are not allowed.";
                return false;
            }

            using var fs = new FileStream(canonical, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length <= 0)
            {
                error = "Rejected empty image file.";
                return false;
            }

            if (fs.Length > MaxEmitImageBytes)
            {
                error = $"Rejected image file exceeding maximum allowed size of {MaxEmitImageBytes / (1024 * 1024)} MB.";
                return false;
            }

            Span<byte> header = stackalloc byte[4];
            int read = fs.Read(header);
            bool isPng = read >= 4 && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47;
            bool isJpeg = read >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF;
            if (!isPng && !isJpeg)
            {
                error = "Rejected file: only valid PNG or JPEG images can be emitted.";
                return false;
            }
        }
        catch (Exception ex)
        {
            error = $"Rejected unreadable image file: {ex.Message}";
            return false;
        }

        fullPath = canonical;
        return true;
    }

    private static bool HasReparsePoint(string fullFilePath, string? boundaryDirWithTrailingSep)
    {
        if (ScreenCapture.IsForbiddenReparsePoint(fullFilePath))
            return true;

        string? stopBoundary = !string.IsNullOrEmpty(boundaryDirWithTrailingSep)
            ? NormalizeDirectoryPrefix(boundaryDirWithTrailingSep).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : null;

        string? dir = Path.GetDirectoryName(fullFilePath);
        while (!string.IsNullOrEmpty(dir))
        {
            if (ScreenCapture.IsForbiddenReparsePoint(dir))
                return true;

            string normalizedDir = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (stopBoundary != null)
            {
                if (string.Equals(normalizedDir, stopBoundary, StringComparison.OrdinalIgnoreCase))
                    break;

                if (!normalizedDir.StartsWith(stopBoundary + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    break;
            }

            string? parent = Path.GetDirectoryName(normalizedDir);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, normalizedDir, StringComparison.OrdinalIgnoreCase))
                break;
            dir = parent;
        }

        return false;
    }

    private static bool IsUncOrDevicePath(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal) ||
            path.StartsWith(@"\/", StringComparison.Ordinal) ||
            path.StartsWith(@"/\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return true;
        }

        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsUnc)
            return true;

        return false;
    }

    private static bool IsDriveRootedLocalPath(string path)
    {
        return path.Length >= 3 &&
               char.IsAsciiLetter(path[0]) &&
               path[1] == ':' &&
               (path[2] == '\\' || path[2] == '/');
    }

    private static bool IsBareScreenshotId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        foreach (char ch in value)
        {
            if (!(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-'))
                return false;
        }
        return true;
    }

    private static string NormalizeDirectoryPrefix(string dir)
    {
        string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full + Path.DirectorySeparatorChar;
    }

    private async Task WriteStdinLineAsync(string jsonLine, CancellationToken ct)
    {
        bool stdinLockHeld = false;
        await _stdinLock.WaitAsync(ct).ConfigureAwait(false);
        stdinLockHeld = true;
        try
        {
            var stdin = _stdin ?? throw new ObjectDisposedException(nameof(_stdin));
            await stdin.WriteLineAsync(jsonLine).ConfigureAwait(false);
            await stdin.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (stdinLockHeld)
            {
                try { _stdinLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task SendRpcErrorAsync(
        int reqId,
        string errorMessage,
        CancellationToken ct,
        string code = ComputerUseErrorCodes.NativeError,
        string operation = "unknown",
        string outcome = "none")
    {
        var reply = new JsonObject
        {
            ["type"] = "rpc_result",
            ["reqId"] = reqId,
            ["ok"] = false,
            ["error"] = errorMessage,
            ["code"] = code,
            ["operation"] = operation,
            ["outcome"] = outcome
        };
        await WriteStdinLineAsync(reply.ToJsonString(JsonOpts), ct).ConfigureAwait(false);
    }

    private async Task HandleRpcAsync(int reqId, string method, JsonObject args, CancellationToken ct)
    {
        JsonObject reply;
        try
        {
            object? result = await DispatchSkyRpcAsync(method, args, ct).ConfigureAwait(false);
            string serialized = JsonSerializer.Serialize(result, JsonOpts);
            reply = new JsonObject
            {
                ["type"] = "rpc_result",
                ["reqId"] = reqId,
                ["ok"] = true,
                ["result"] = JsonNode.Parse(serialized)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var errInfo = ComputerUseErrorClassifier.Classify(ex, method);
            reply = new JsonObject
            {
                ["type"] = "rpc_result",
                ["reqId"] = reqId,
                ["ok"] = false,
                ["error"] = errInfo.Message,
                ["code"] = errInfo.Code,
                ["operation"] = errInfo.Operation,
                ["outcome"] = errInfo.Outcome
            };
        }

        await WriteStdinLineAsync(reply.ToJsonString(JsonOpts), ct).ConfigureAwait(false);
    }

    private async Task<object?> DispatchSkyRpcAsync(string method, JsonObject args, CancellationToken ct)
    {
        switch (method)
        {
            case "list_apps":
                return _svc.Windows.ListApps(Str(args, "query"), Bool(args, "include_installed", true));

            case "launch_app":
            {
                var (ok, launchMethod, wins) = await _svc.Windows.LaunchAppAsync(
                    ReqStr(args, "app"), Str(args, "arguments"), Int(args, "wait_ms", 3000), ct).ConfigureAwait(false);
                return new { launched = ok, launchMethod, windows = wins };
            }

            case "list_windows":
                return _svc.Windows.ListWindows(
                    Str(args, "query"),
                    NullInt(args, "pid"),
                    Bool(args, "include_minimized", true),
                    Bool(args, "include_system_overlays", false));

            case "get_window":
                return _svc.Windows.GetWindow(ReqLong(args, "window_id"));

            case "activate_window":
                return _svc.Windows.ActivateWindow(ReqLong(args, "window_id"));

            case "get_window_state":
            {
                var stateRes = await _svc.GetWindowStateAsync(
                    windowId: NullLong(args, "window_id"),
                    includeScreenshot: Bool(args, "include_screenshot", true),
                    includeText: Bool(args, "include_text", true),
                    includeOcr: Bool(args, "include_ocr", false),
                    annotate: Bool(args, "annotate", false),
                    maxElements: Int(args, "max_elements", UiaEngine.DefaultMaxElements),
                    maxWidth: Int(args, "max_width", ScreenCapture.DefaultWindowMaxWidth),
                    includePopups: Bool(args, "include_popups", true),
                    preferWgc: Bool(args, "prefer_wgc", true),
                    format: Str(args, "format"),
                    quality: Int(args, "quality", 85),
                    ct: ct,
                    ocrLanguage: Str(args, "ocr_lang"),
                    includeBounds: Bool(args, "include_bounds", false),
                    cropRegion: ParsePixelRect(args, "region"),
                    persistToDisk: Bool(args, "emit", false)).ConfigureAwait(false);
                RecordScreenshots(stateRes.Screenshots);
                return stateRes;
            }

            case "inspect_region":
            {
                var regionRes = await _svc.InspectRegionAsync(
                    windowId: NullLong(args, "window_id"),
                    region: Str(args, "region"),
                    x: NullDbl(args, "x"),
                    y: NullDbl(args, "y"),
                    width: NullDbl(args, "width"),
                    height: NullDbl(args, "height"),
                    zoom: Dbl(args, "zoom", 2.0),
                    includeOcr: Bool(args, "include_ocr", true),
                    preferWgc: Bool(args, "prefer_wgc", true),
                    format: Str(args, "format"),
                    quality: Int(args, "quality", 85),
                    ct: ct,
                    ocrLanguage: Str(args, "ocr_lang"),
                    persistToDisk: Bool(args, "emit", false)).ConfigureAwait(false);
                RecordScreenshotInfo(regionRes.Screenshot);
                return regionRes;
            }

            case "click":
            {
                var actionRes = await _svc.ClickAsync(
                    windowId: NullLong(args, "window_id"),
                    elementIndex: NullInt(args, "element_index"),
                    x: NullDbl(args, "x"),
                    y: NullDbl(args, "y"),
                    screenshotId: Str(args, "screenshot_id"),
                    button: Str(args, "button") ?? "left",
                    clickCount: Int(args, "click_count", Int(args, "clicks", 1)),
                    modifiers: StrList(args, "modifiers"),
                    refresh: Str(args, "refresh") ?? "none",
                    settleMs: Int(args, "settle_ms", 180),
                    ct: ct,
                    restoreFocus: Bool(args, "restore_focus", false),
                    target: ParseTargetSelector(args, "target")).ConfigureAwait(false);
                RecordScreenshots(actionRes.RefreshedState?.Screenshots);
                return actionRes;
            }

            case "set_value":
            {
                var actionRes = await _svc.SetValueAsync(
                    ReqLong(args, "window_id"), NullInt(args, "element_index"), ReqStr(args, "value"),
                    Str(args, "refresh") ?? "none", Int(args, "settle_ms", 180), ct,
                    sensitive: Bool(args, "sensitive", false),
                    restoreFocus: Bool(args, "restore_focus", false),
                    target: ParseTargetSelector(args, "target")).ConfigureAwait(false);
                RecordScreenshots(actionRes.RefreshedState?.Screenshots);
                return actionRes;
            }

            case "type_text":
            {
                var actionRes = await _svc.TypeTextAsync(
                    NullLong(args, "window_id"), ReqStr(args, "text"),
                    Str(args, "method") ?? "auto", Bool(args, "clear_first", false),
                    Bool(args, "press_enter", false), Str(args, "refresh") ?? "none",
                    Int(args, "settle_ms", 180), ct,
                    sensitive: Bool(args, "sensitive", false),
                    restoreFocus: Bool(args, "restore_focus", false)).ConfigureAwait(false);
                RecordScreenshots(actionRes.RefreshedState?.Screenshots);
                return actionRes;
            }

            case "press_key":
            {
                var actionRes = await _svc.PressKeyAsync(
                    NullLong(args, "window_id"), Str(args, "key") ?? ReqStr(args, "keys"),
                    Int(args, "repeat", 1), Int(args, "hold_ms", 0), Bool(args, "scancode", false),
                    Int(args, "interval_ms", 45), Str(args, "refresh") ?? "none",
                    Int(args, "settle_ms", 180), ct,
                    allowScreenReaderKeys: Bool(args, "allow_screen_reader_keys", false),
                    restoreFocus: Bool(args, "restore_focus", false)).ConfigureAwait(false);
                RecordScreenshots(actionRes.RefreshedState?.Screenshots);
                return actionRes;
            }

            case "hold_key":
            {
                var actionRes = await _svc.HoldKeyAsync(
                    NullLong(args, "window_id"), ReqStr(args, "key"),
                    Int(args, "duration_ms", 500), Bool(args, "scancode", true),
                    Str(args, "refresh") ?? "none", Int(args, "settle_ms", 180), ct,
                    allowScreenReaderKeys: Bool(args, "allow_screen_reader_keys", false),
                    restoreFocus: Bool(args, "restore_focus", false)).ConfigureAwait(false);
                RecordScreenshots(actionRes.RefreshedState?.Screenshots);
                return actionRes;
            }

            case "mouse_relative":
            {
                var actionRes = await _svc.MouseRelativeAsync(
                    NullLong(args, "window_id"), Int(args, "dx", 0), Int(args, "dy", 0),
                    Int(args, "steps", 12), Int(args, "duration_ms", 180),
                    Str(args, "refresh") ?? "none", Int(args, "settle_ms", 180), ct).ConfigureAwait(false);
                RecordScreenshots(actionRes.RefreshedState?.Screenshots);
                return actionRes;
            }

            case "scroll":
            {
                var actionRes = await _svc.ScrollAsync(
                    NullLong(args, "window_id"), ReqDbl(args, "x"), ReqDbl(args, "y"),
                    Int(args, "scroll_x", 0), Int(args, "scroll_y", 0),
                    Str(args, "screenshot_id"), Str(args, "refresh") ?? "none",
                    Int(args, "settle_ms", 180), ct).ConfigureAwait(false);
                RecordScreenshots(actionRes.RefreshedState?.Screenshots);
                return actionRes;
            }

            case "drag":
            {
                var actionRes = await _svc.DragAsync(
                    NullLong(args, "window_id"), ReqDbl(args, "from_x"), ReqDbl(args, "from_y"),
                    ReqDbl(args, "to_x"), ReqDbl(args, "to_y"),
                    Str(args, "screenshot_id"), Str(args, "button") ?? "left",
                    Int(args, "duration_ms", 280), Str(args, "refresh") ?? "none",
                    Int(args, "settle_ms", 180), ct).ConfigureAwait(false);
                RecordScreenshots(actionRes.RefreshedState?.Screenshots);
                return actionRes;
            }

            case "secondary_action":
            {
                var actionRes = await _svc.PerformSecondaryActionAsync(
                    ReqLong(args, "window_id"), NullInt(args, "element_index"), ReqStr(args, "action"),
                    Str(args, "refresh") ?? "none", Int(args, "settle_ms", 180), ct,
                    target: ParseTargetSelector(args, "target")).ConfigureAwait(false);
                RecordScreenshots(actionRes.RefreshedState?.Screenshots);
                return actionRes;
            }

            case "sequence":
            {
                if (!args.TryGetPropertyValue("steps", out var stepsNode) || stepsNode is not JsonArray steps)
                    throw new ArgumentException("steps array required.");
                var actionRes = await _svc.ExecuteSequenceAsync(
                    NullLong(args, "window_id"), steps, Bool(args, "scancode", true),
                    Str(args, "refresh") ?? "screenshot", Int(args, "settle_ms", 180), ct).ConfigureAwait(false);
                RecordScreenshots(actionRes.RefreshedState?.Screenshots);
                return actionRes;
            }

            case "screenshot":
            {
                var curtain = _svc.Windows.DetectScreenCurtain();
                var shot = _svc.Capture.CaptureDesktop(
                    _svc.State, NullInt(args, "monitor_index"),
                    Bool(args, "grid", false), Bool(args, "cursor", true),
                    Int(args, "max_width", ScreenCapture.DefaultDesktopMaxWidth), Str(args, "output_path"),
                    Str(args, "format"), Int(args, "quality", 85),
                    screenCurtainActive: curtain != null);
                RecordScreenshotInfo(shot);
                string? warning = curtain != null
                    ? $"{curtain.Provider} Screen Curtain ({curtain.Process}) is active, so full-desktop capture sees the black privacy curtain. Use computer_get_window_state to inspect individual windows privately without disabling Screen Curtain."
                    : null;
                return new
                {
                    screenshot = shot,
                    monitors = _svc.Capture.ListMonitors(),
                    screenCurtain = curtain,
                    warning
                };
            }

            case "release_all_inputs":
            {
                bool commonMods = Bool(args, "release_common_modifiers", false);
                var (keysReleased, mouseReleased) = _svc.Input.ReleaseAllHeldInputs(commonMods);
                return new
                {
                    status = "ok",
                    keysReleased,
                    mouseButtonsReleased = mouseReleased,
                    releasedCommonModifiers = commonMods
                };
            }

            case "read_pixels":
            {
                var points = ParsePixelPoints(args, "points");
                return await _svc.ReadPixelsAsync(
                    windowId: NullLong(args, "window_id"),
                    points: points,
                    screenshotId: Str(args, "screenshot_id"),
                    afterSerial: NullLong(args, "after_serial") ?? 0,
                    waitMs: Int(args, "wait_ms", 0),
                    preferWgc: Bool(args, "prefer_wgc", true),
                    ct: ct).ConfigureAwait(false);
            }

            case "wait_for":
            {
                var target = ParseTargetSelector(args, "target")
                    ?? throw new ComputerUseException(ComputerUseErrorCodes.InvalidArgument, "wait_for", "none", "Missing required 'target' selector.");
                return await _svc.WaitForElementAsync(
                    windowId: NullLong(args, "window_id"),
                    target: target,
                    state: Str(args, "state") ?? "visible",
                    timeoutMs: Int(args, "timeout_ms", 5000),
                    throwOnTimeout: Bool(args, "throw_on_timeout", true),
                    ct: ct).ConfigureAwait(false);
            }

            case "wait_for_change":
            {
                string afterId = Str(args, "after_screenshot_id") ?? Str(args, "after_id")
                    ?? throw new ComputerUseException(ComputerUseErrorCodes.InvalidArgument, "wait_for_change", "none", "Missing required 'after_id' or 'after_screenshot_id'.");

                string? regionPreset = null;
                double? rx = NullDbl(args, "x");
                double? ry = NullDbl(args, "y");
                double? rw = NullDbl(args, "width");
                double? rh = NullDbl(args, "height");
                if (args.TryGetPropertyValue("region", out var regionNode) && regionNode != null)
                {
                    if (regionNode is JsonValue rv && rv.TryGetValue<string>(out var rStr))
                    {
                        regionPreset = rStr;
                    }
                    else if (regionNode is JsonObject ro)
                    {
                        rx = ReqDbl(ro, "x");
                        ry = ReqDbl(ro, "y");
                        rw = ReqDbl(ro, "width");
                        rh = ReqDbl(ro, "height");
                    }
                    else
                    {
                        throw new ArgumentException("Parameter 'region' must be a preset string or {x, y, width, height} object.");
                    }
                }

                var changeRes = await _svc.WaitForChangeAsync(
                    windowId: NullLong(args, "window_id"),
                    afterScreenshotId: afterId,
                    region: regionPreset,
                    x: rx,
                    y: ry,
                    width: rw,
                    height: rh,
                    timeoutMs: Int(args, "timeout_ms", 5000),
                    preferWgc: Bool(args, "prefer_wgc", true),
                    format: Str(args, "format"),
                    quality: Int(args, "quality", 85),
                    throwOnTimeout: Bool(args, "throw_on_timeout", true),
                    ct: ct).ConfigureAwait(false);
                RecordScreenshotInfo(changeRes.Screenshot);
                return changeRes;
            }

            case "wait":
                return await _svc.WaitForAsync(
                    Int(args, "ms", 500),
                    Str(args, "wait_for_window_title"),
                    Int(args, "timeout_ms", 5000),
                    ct).ConfigureAwait(false);

            default:
                throw new ArgumentException($"Unknown sky RPC method: {method}");
        }
    }

    internal static string CapTextWithHeadTail(
        string? text,
        int maxChars,
        out bool truncated,
        out int omittedChars,
        int extraDroppedChars = 0)
    {
        int safeExtra = Math.Max(0, extraDroppedChars);
        if (string.IsNullOrEmpty(text))
        {
            if (safeExtra <= 0)
            {
                truncated = false;
                omittedChars = 0;
                return "";
            }

            truncated = true;
            omittedChars = safeExtra;
            string emptyMarker = $"... [truncated {omittedChars} chars; write only essential fields or inspect selectively] ...";
            return emptyMarker.Length <= maxChars ? emptyMarker : emptyMarker[..Math.Max(0, maxChars)];
        }

        if (text.Length <= maxChars && safeExtra <= 0)
        {
            truncated = false;
            omittedChars = 0;
            return text;
        }

        truncated = true;
        if (maxChars < 120)
        {
            int keep = Math.Max(0, Math.Min(maxChars, text.Length));
            omittedChars = (text.Length - keep) + safeExtra;
            return text[..keep];
        }

        int approxOmitted = Math.Max(1, text.Length - maxChars) + safeExtra;
        string marker = $"\n... [truncated {approxOmitted} chars; write only essential fields or inspect selectively] ...\n";
        int budget = Math.Max(0, maxChars - marker.Length);
        int headLen = (int)(budget * 0.7);
        int tailLen = budget - headLen;
        if (headLen + tailLen > text.Length)
        {
            headLen = Math.Min(headLen, text.Length);
            tailLen = Math.Min(tailLen, text.Length - headLen);
        }

        omittedChars = Math.Max(0, text.Length - (headLen + tailLen)) + safeExtra;
        marker = $"\n... [truncated {omittedChars} chars; write only essential fields or inspect selectively] ...\n";
        budget = Math.Max(0, maxChars - marker.Length);
        headLen = (int)(budget * 0.7);
        tailLen = budget - headLen;
        if (headLen + tailLen > text.Length)
        {
            headLen = Math.Min(headLen, text.Length);
            tailLen = Math.Min(tailLen, text.Length - headLen);
        }

        omittedChars = Math.Max(0, text.Length - (headLen + tailLen)) + safeExtra;
        marker = $"\n... [truncated {omittedChars} chars; write only essential fields or inspect selectively] ...\n";
        if (headLen + marker.Length + tailLen > maxChars)
        {
            int over = (headLen + marker.Length + tailLen) - maxChars;
            int trimTail = Math.Min(tailLen, over);
            tailLen -= trimTail;
            over -= trimTail;
            if (over > 0) headLen = Math.Max(0, headLen - over);
            omittedChars = Math.Max(0, text.Length - (headLen + tailLen)) + safeExtra;
        }

        return string.Concat(
            text.AsSpan(0, headLen),
            marker,
            tailLen > 0 ? text.AsSpan(text.Length - tailLen, tailLen) : ReadOnlySpan<char>.Empty);
    }

    private static string Truncate(string? value, int maxLen)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Length <= maxLen ? value : value[..maxLen] + "...";
    }

    private static string? TryGetString(JsonObject o, string k)
    {
        if (!o.TryGetPropertyValue(k, out var node) || node is not JsonValue val)
            return null;
        return val.TryGetValue<string>(out var s) ? s : null;
    }

    private static int? TryGetInt(JsonObject o, string k)
    {
        if (!o.TryGetPropertyValue(k, out var node) || node is not JsonValue val)
            return null;
        if (val.TryGetValue<int>(out var i)) return i;
        if (val.TryGetValue<long>(out var l) && l >= int.MinValue && l <= int.MaxValue) return (int)l;
        if (val.TryGetValue<double>(out var d) && double.IsFinite(d) && d >= int.MinValue && d <= int.MaxValue)
            return Convert.ToInt32(d);
        return null;
    }

    private static bool? TryGetBool(JsonObject o, string k)
    {
        if (!o.TryGetPropertyValue(k, out var node) || node is not JsonValue val)
            return null;
        return val.TryGetValue<bool>(out var b) ? b : null;
    }

    private static string? Str(JsonObject o, string k)
    {
        if (!o.TryGetPropertyValue(k, out var node) || node == null) return null;
        if (node is JsonValue val && val.TryGetValue<string>(out var s)) return s;
        throw new ArgumentException($"Parameter '{k}' must be a string.");
    }

    private static string ReqStr(JsonObject o, string k) =>
        Str(o, k) ?? throw new ArgumentException($"Missing '{k}'");

    private static bool Bool(JsonObject o, string k, bool d)
    {
        if (!o.TryGetPropertyValue(k, out var node) || node == null) return d;
        if (node is JsonValue val && val.TryGetValue<bool>(out var b)) return b;
        throw new ArgumentException($"Parameter '{k}' must be a boolean.");
    }

    private static int Int(JsonObject o, string k, int d) => NullInt(o, k) ?? d;

    private static int ReqInt(JsonObject o, string k) =>
        NullInt(o, k) ?? throw new ArgumentException($"Missing '{k}'");

    private static int? NullInt(JsonObject o, string k)
    {
        if (!o.TryGetPropertyValue(k, out var node) || node == null) return null;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<int>(out var i)) return i;
            if (val.TryGetValue<long>(out var l) && l >= int.MinValue && l <= int.MaxValue) return (int)l;
            if (val.TryGetValue<double>(out var d) && double.IsFinite(d) && d >= int.MinValue && d <= int.MaxValue)
                return Convert.ToInt32(d);
        }
        throw new ArgumentException($"Parameter '{k}' must be an integer.");
    }

    private static long ReqLong(JsonObject o, string k) =>
        NullLong(o, k) ?? throw new ArgumentException($"Missing '{k}'");

    private static long? NullLong(JsonObject o, string k)
    {
        if (!o.TryGetPropertyValue(k, out var node) || node == null) return null;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<long>(out var l)) return l;
            if (val.TryGetValue<int>(out var i)) return i;
            if (val.TryGetValue<double>(out var d) && double.IsFinite(d) && d >= long.MinValue && d <= long.MaxValue)
                return Convert.ToInt64(d);
        }
        throw new ArgumentException($"Parameter '{k}' must be an integer.");
    }

    private static double Dbl(JsonObject o, string k, double d) => NullDbl(o, k) ?? d;

    private static double ReqDbl(JsonObject o, string k) =>
        NullDbl(o, k) ?? throw new ArgumentException($"Missing '{k}'");

    private static double? NullDbl(JsonObject o, string k)
    {
        if (!o.TryGetPropertyValue(k, out var node) || node == null) return null;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
            if (val.TryGetValue<long>(out var l)) return l;
            if (val.TryGetValue<int>(out var i)) return i;
        }
        throw new ArgumentException($"Parameter '{k}' must be a finite number.");
    }

    private static UiaTargetSelector? ParseTargetSelector(JsonObject o, string k)
    {
        if (!o.TryGetPropertyValue(k, out var node) || node == null) return null;
        if (node is not JsonObject to)
            throw new ArgumentException($"Parameter '{k}' must be an object with name, role, or automationId.");

        string? name = Str(to, "name");
        string? role = Str(to, "role");
        string? autoId = Str(to, "automationId") ?? Str(to, "automation_id");

        if (name != null && name.Length == 0)
            throw new ArgumentException("target.name must not be empty.");
        if (role != null && string.IsNullOrWhiteSpace(role))
            throw new ArgumentException("target.role must not be empty.");
        if (autoId != null && autoId.Length == 0)
            throw new ArgumentException("target.automationId must not be empty.");

        var selector = new UiaTargetSelector { Name = name, Role = role, AutomationId = autoId };
        if (!selector.HasAnyCriterion)
            throw new ArgumentException("target must specify at least one of name, role, or automationId.");
        return selector;
    }

    private static PixelRect? ParsePixelRect(JsonObject o, string k)
    {
        if (!o.TryGetPropertyValue(k, out var node) || node == null) return null;
        if (node is not JsonObject ro)
            throw new ArgumentException($"Parameter '{k}' must be an object {{x, y, width, height}}.");

        int x = ReqInt(ro, "x");
        int y = ReqInt(ro, "y");
        int w = ReqInt(ro, "width");
        int h = ReqInt(ro, "height");
        if (x < 0 || y < 0 || w <= 0 || h <= 0)
            throw new ArgumentException($"Parameter '{k}' requires x >= 0, y >= 0, width > 0, and height > 0.");
        return new PixelRect(x, y, w, h);
    }

    internal static List<PixelPoint> ParsePixelPoints(JsonObject o, string k)
    {
        if (!o.TryGetPropertyValue(k, out var node) || node is not JsonArray arr || arr.Count == 0)
            throw new ArgumentException($"Parameter '{k}' must be a non-empty array of {{x, y}} objects.");
        if (arr.Count > MaxReadPixelPoints)
            throw new ArgumentException($"Parameter '{k}' contains {arr.Count} points, exceeding maximum allowed ({MaxReadPixelPoints}).");

        var list = new List<PixelPoint>(arr.Count);
        foreach (var item in arr)
        {
            if (item is not JsonObject po)
                throw new ArgumentException($"Each item in '{k}' must be an object {{x, y}}.");
            int x = ReqInt(po, "x");
            int y = ReqInt(po, "y");
            if (x < 0 || y < 0)
                throw new ArgumentException($"Pixel coordinates in '{k}' must be non-negative integers.");
            list.Add(new PixelPoint(x, y));
        }
        return list;
    }

    private static List<string>? StrList(JsonObject o, string k)
    {
        if (!o.TryGetPropertyValue(k, out var node) || node == null) return null;
        if (node is not JsonArray arr)
            throw new ArgumentException($"Parameter '{k}' must be an array of strings.");

        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            if (item == null) continue;
            if (item is JsonValue val && val.TryGetValue<string>(out var s))
                list.Add(s);
            else
                throw new ArgumentException($"Parameter '{k}' elements must be strings.");
        }
        return list;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Reset();
        _evalLock.Dispose();
        _stdinLock.Dispose();
        _rpcDispatchLock.Dispose();
    }
}
