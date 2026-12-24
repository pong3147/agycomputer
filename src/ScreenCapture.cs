using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using static ComputerUseServer.NativeMethods;

namespace ComputerUseServer;

internal readonly record struct BlankAnalysis(bool IsAllTransparent, bool IsAllBlack, bool IsUniformColor);

public sealed class OcrRunResult
{
    [JsonPropertyName("succeeded")] public bool Succeeded { get; set; }
    [JsonPropertyName("lines")] public List<OcrLineInfo> Lines { get; set; } = new();
    [JsonPropertyName("language")] public string? Language { get; set; }
    [JsonPropertyName("availableLanguages")] public List<string> AvailableLanguages { get; set; } = new();
    [JsonPropertyName("warning")] public string? Warning { get; set; }
}

public sealed class RegionInspectResult
{
    [JsonPropertyName("status")] public string Status { get; set; } = "ok";
    [JsonPropertyName("window")] public WindowInfo? Window { get; set; }
    [JsonPropertyName("region")] public string Region { get; set; } = "";
    [JsonPropertyName("screenshot")] public ScreenshotInfo? Screenshot { get; set; }
    [JsonPropertyName("ocr")] public List<OcrLineInfo>? Ocr { get; set; }
    [JsonPropertyName("ocrText")] public string? OcrText { get; set; }
    [JsonPropertyName("ocrLanguage")] public string? OcrLanguage { get; set; }
    [JsonPropertyName("screenCurtain")] public ScreenCurtainInfo? ScreenCurtain { get; set; }
    [JsonPropertyName("screenCurtainActive")] public bool ScreenCurtainActive { get; set; }
    [JsonPropertyName("warnings")] public List<string>? Warnings { get; set; }
}

public sealed class ScreenCapture : IDisposable
{
    private const int DefaultMaxRetainedTempFiles = 80;
    private const int MaxRegionDimension = 2200;
    private const int MDT_EFFECTIVE_DPI = 0;
    internal const int DefaultWindowMaxWidth = 1280;
    internal const int DefaultDesktopMaxWidth = 1280;
    internal const string DefaultImageFormat = "jpeg";

    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);
    private const uint IO_REPARSE_TAG_ONEDRIVE = 0x80000021;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WIN32_FIND_DATAW
    {
        public uint dwFileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string cAlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileW(string lpFileName, out WIN32_FIND_DATAW lpFindFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindClose(IntPtr hFindFile);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    internal static readonly string[] ValidRegionPresets =
    {
        "full", "top", "bottom", "left", "right", "center",
        "top_left", "top_right", "bottom_left", "bottom_right",
        "dialog_bottom", "subtitle", "hud_top",
        "minimap_tl", "minimap_tr", "minimap_bl", "minimap_br"
    };

    public static string TempRootDir { get; } =
        Path.Combine(Path.GetTempPath(), "antigravity_computer_use");

    public static string TempDir { get; } =
        Path.Combine(TempRootDir, $"pid_{Environment.ProcessId}");

    private static int _liveInstances;
    private static int _staleCleanedOnce;

    private readonly WindowManager _windowManager;
    private readonly WgcCapture _wgc = new();
    private int _saveCounter;
    private int _disposed;

    public bool IsWgcSupported => _wgc.IsSupported;
    public string? WgcLastError => _wgc.LastError;
    public string? LastCaptureWarning { get; private set; }
    public string? LastOcrLanguage { get; private set; }
    public string? LastOcrWarning { get; private set; }

    public bool TryWarmUpWgc(out string? error) => _wgc.TryWarmUpDevice(out error);
    public void NotifyWindowInput(IntPtr hwnd) => _wgc.NotifyWindowInput(hwnd);
    public void InvalidateWgcSession(IntPtr hwnd) => _wgc.InvalidateSession(hwnd);
    public void PruneWgcSessions() => _wgc.PruneIdleAndClosedSessions();
    internal int CachedWgcSessionCount => _wgc.CachedSessionCount;

    public ScreenCapture() : this(null)
    {
    }

    public ScreenCapture(WindowManager? windowManager)
    {
        _windowManager = windowManager ?? new WindowManager();
        Interlocked.Increment(ref _liveInstances);
        Directory.CreateDirectory(TempDir);
        PruneTempFiles(TempDir, DefaultMaxRetainedTempFiles);
        if (Interlocked.Exchange(ref _staleCleanedOnce, 1) == 0)
        {
            CleanupStaleProcessDirs(TempRootDir);
        }
    }

    public void CleanupTempDir()
    {
        try
        {
            if (Directory.Exists(TempDir))
            {
                Directory.Delete(TempDir, recursive: true);
            }
        }
        catch
        {
            try
            {
                if (Directory.Exists(TempDir))
                {
                    foreach (var file in Directory.EnumerateFiles(TempDir))
                    {
                        try { File.Delete(file); } catch { }
                    }
                    Directory.Delete(TempDir, recursive: false);
                }
            }
            catch { }
        }
    }

    internal static bool IsPathInsideTempDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        if (HasUncOrDevicePrefix(path))
            return false;

        try
        {
            string full = Path.GetFullPath(path);
            string tempPrefix = EnsureTrailingSeparator(Path.GetFullPath(TempDir));
            return full.StartsWith(tempPrefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    internal static int CleanupStaleProcessDirs(string rootDir)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
            return 0;

        int removed = 0;
        int currentPid = Environment.ProcessId;
        DateTime staleCutoffUtc = DateTime.UtcNow.AddHours(-24);

        try
        {
            foreach (var dirPath in Directory.EnumerateDirectories(rootDir, "pid_*"))
            {
                try
                {
                    var dirInfo = new DirectoryInfo(dirPath);
                    if (IsForbiddenReparsePoint(dirInfo.FullName))
                        continue;

                    string name = dirInfo.Name;
                    if (!name.StartsWith("pid_", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string rest = name[4..];
                    int sepIdx = rest.IndexOf('_');
                    string pidPart = sepIdx >= 0 ? rest[..sepIdx] : rest;
                    if (!int.TryParse(pidPart, out int pid) || pid <= 0)
                        continue;

                    if (pid == currentPid)
                        continue;

                    if (!IsProcessAliveForDir(pid, dirInfo, staleCutoffUtc))
                    {
                        Directory.Delete(dirPath, recursive: true);
                        removed++;
                    }
                }
                catch { }
            }
        }
        catch { }

        return removed;
    }

    private static bool IsProcessAliveForDir(int pid, DirectoryInfo dirInfo, DateTime staleCutoffUtc)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited)
                return false;

            // Detect recycled PIDs on dirs older than 24h.
            if (dirInfo.LastWriteTimeUtc < staleCutoffUtc)
            {
                try
                {
                    if (proc.StartTime.ToUniversalTime() > dirInfo.LastWriteTimeUtc.AddMinutes(1))
                        return false;
                }
                catch { }
            }
            return true;
        }
        catch (ArgumentException)
        {
            return false; // Process no longer exists
        }
        catch
        {
            // Access denied or transient race: assume alive so we never disturb another instance.
            return true;
        }
    }

    private static string EnsureTrailingSeparator(string dirPath)
    {
        if (string.IsNullOrEmpty(dirPath)) return dirPath;
        return dirPath.EndsWith(Path.DirectorySeparatorChar) || dirPath.EndsWith(Path.AltDirectorySeparatorChar)
            ? dirPath
            : dirPath + Path.DirectorySeparatorChar;
    }

    private static bool HasUncOrDevicePrefix(string rawPath)
    {
        if (string.IsNullOrEmpty(rawPath)) return false;
        if (rawPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            rawPath.StartsWith("//", StringComparison.Ordinal) ||
            rawPath.StartsWith(@"\/", StringComparison.Ordinal) ||
            rawPath.StartsWith(@"/\", StringComparison.Ordinal))
        {
            return true;
        }

        if (Uri.TryCreate(rawPath, UriKind.Absolute, out var uri) && uri.IsUnc)
            return true;

        return false;
    }

    private static bool IsReservedWindowsDeviceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;

        // Win32 treats the stem before the first dot (ignoring trailing spaces/dots) as a DOS device name
        // (e.g., CON.png, CON.foo.png, NUL .jpg, COM1.png, LPT9.png).
        string trimmed = name.TrimEnd('.', ' ');
        int dotIdx = trimmed.IndexOf('.');
        string stem = (dotIdx >= 0 ? trimmed[..dotIdx] : trimmed).TrimEnd('.', ' ').ToUpperInvariant();

        if (stem is "CON" or "PRN" or "AUX" or "NUL")
            return true;

        if (stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            stem[3] is >= '1' and <= '9')
        {
            return true;
        }

        return false;
    }

    private static bool IsCloudPlaceholderReparseTag(uint reparseTag)
    {
        // Windows Cloud Files / OneDrive Known Folder Move reparse tags (IO_REPARSE_TAG_CLOUD_* = 0x9000*01A)
        // and legacy IO_REPARSE_TAG_ONEDRIVE (0x80000021).
        return reparseTag == IO_REPARSE_TAG_ONEDRIVE || (reparseTag & 0xFFFF0FFF) == 0x9000001A;
    }

    internal static bool IsForbiddenReparsePoint(string fullPath)
    {
        string trimmed = fullPath.TrimEnd('\\', '/');
        if (trimmed.Length <= 2) return false; // Drive root like "C:"

        // First check .NET's LinkTarget (detects symlinks and NTFS junctions, even dangling ones).
        try
        {
            var fi = new FileInfo(trimmed);
            if (fi.LinkTarget != null)
                return true;
        }
        catch { }

        try
        {
            var di = new DirectoryInfo(trimmed);
            if (di.LinkTarget != null)
                return true;
        }
        catch { }

        // Inspect exact Win32 reparse tag so non-cloud reparse points (symlinks, junctions, mount points,
        // WSL symlinks, appexec links) are blocked while OneDrive Known Folder Move directories still work.
        IntPtr hFind = FindFirstFileW(trimmed, out var data);
        if (hFind != INVALID_HANDLE_VALUE)
        {
            try
            {
                bool isReparse = (data.dwFileAttributes & (uint)FileAttributes.ReparsePoint) != 0;
                if (isReparse && !IsCloudPlaceholderReparseTag(data.dwReserved0))
                    return true;
            }
            finally
            {
                FindClose(hFind);
            }
        }

        return false;
    }

    private static bool IsUnderRoot(string fullPath, string? rootDir)
    {
        if (string.IsNullOrWhiteSpace(rootDir))
            return false;
        try
        {
            string normRoot = EnsureTrailingSeparator(Path.GetFullPath(rootDir));
            return fullPath.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsAllowedOutputDirectory(string fullPath)
    {
        string?[] blockedRoots =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        };

        foreach (var blocked in blockedRoots)
        {
            if (IsUnderRoot(fullPath, blocked))
                return false;
        }

        string?[] allowedRoots =
        {
            Path.GetTempPath(),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        };

        foreach (var allowed in allowedRoots)
        {
            if (IsUnderRoot(fullPath, allowed))
                return true;
        }

        // Also allow current working directory when it is not a drive root or blocked system folder.
        try
        {
            string cwd = Path.GetFullPath(Environment.CurrentDirectory);
            string? cwdRoot = Path.GetPathRoot(cwd);
            bool isDriveRoot = !string.IsNullOrEmpty(cwdRoot) &&
                string.Equals(EnsureTrailingSeparator(cwd), EnsureTrailingSeparator(cwdRoot), StringComparison.OrdinalIgnoreCase);

            if (!isDriveRoot && !blockedRoots.Any(b => IsUnderRoot(cwd, b)) && IsUnderRoot(fullPath, cwd))
                return true;
        }
        catch { }

        return false;
    }

    internal static string NormalizeImageFormat(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
            return DefaultImageFormat;

        string norm = format.Trim().ToLowerInvariant();
        return norm switch
        {
            "png" => "png",
            "jpeg" or "jpg" => "jpeg",
            _ => throw new ArgumentException($"Unsupported image format '{format}'. Supported formats: 'png', 'jpeg'.")
        };
    }

    internal static string ValidateAndResolveOutputPath(
        string outputPath,
        string? requestedFormat,
        out string resolvedFormat)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("output_path cannot be empty.");

        string raw = outputPath.Trim();
        if (raw.IndexOf('\0') >= 0)
            throw new ArgumentException("output_path contains an invalid NUL character.");

        // Reject UNC / SMB / Windows device paths BEFORE touching the filesystem (prevents SMB NTLM leaks).
        if (HasUncOrDevicePrefix(raw))
        {
            throw new ArgumentException(
                "output_path must be a local drive path; UNC/SMB network paths and Windows device paths (\\\\, //, \\\\?\\, \\\\.\\) are rejected.");
        }

        // Reject NTFS Alternate Data Streams (any ':' after drive letter prefix).
        int firstColon = raw.IndexOf(':');
        if (firstColon >= 0)
        {
            if (firstColon != 1 || !char.IsLetter(raw[0]) || raw.IndexOf(':', firstColon + 1) >= 0)
            {
                throw new ArgumentException("output_path contains an invalid drive or alternate data stream specifier.");
            }
        }

        // Reject '..' traversal segments and Windows DOS reserved device names explicitly.
        var rawSegments = raw.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Any(s => s == ".."))
        {
            throw new ArgumentException("output_path must not contain '..' path traversal segments.");
        }
        foreach (string seg in rawSegments)
        {
            if (seg.Length == 2 && char.IsLetter(seg[0]) && seg[1] == ':')
                continue;
            if (IsReservedWindowsDeviceName(seg))
            {
                throw new ArgumentException(
                    $"output_path '{outputPath}' contains a reserved Windows DOS device name ('{seg}') and is not allowed.");
            }
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(raw);
        }
        catch (Exception ex)
        {
            throw new ArgumentException($"Invalid output_path '{outputPath}': {ex.Message}", ex);
        }

        if (HasUncOrDevicePrefix(fullPath) ||
            fullPath.Length < 3 || !char.IsLetter(fullPath[0]) || fullPath[1] != ':' ||
            (fullPath[2] != '\\' && fullPath[2] != '/'))
        {
            throw new ArgumentException("output_path must resolve to a local drive path.");
        }

        string resolvedFileName = Path.GetFileName(fullPath);
        string resolvedBaseName = Path.GetFileNameWithoutExtension(fullPath);
        if (IsReservedWindowsDeviceName(resolvedFileName) || IsReservedWindowsDeviceName(resolvedBaseName))
        {
            throw new ArgumentException(
                $"output_path '{outputPath}' uses a reserved Windows DOS device name ('{resolvedFileName}') and is not allowed.");
        }

        if (!IsAllowedOutputDirectory(fullPath))
        {
            throw new ArgumentException(
                $"output_path '{outputPath}' must reside inside an allowed user directory (Temp, UserProfile, Desktop, Documents, Pictures, or non-system working directory).");
        }

        string ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (ext is not (".png" or ".jpg" or ".jpeg"))
        {
            throw new ArgumentException(
                $"Invalid output_path extension '{ext}'. Only '.png', '.jpg', and '.jpeg' files are allowed.");
        }

        if (Directory.Exists(fullPath))
        {
            throw new ArgumentException("output_path refers to an existing directory, not an image file.");
        }

        // Refuse symlinks / junctions / non-cloud reparse points on the target file and all existing ancestors.
        if (IsForbiddenReparsePoint(fullPath))
        {
            throw new ArgumentException("output_path must not be a symlink, junction, or reparse point.");
        }

        string? curDir = Path.GetDirectoryName(fullPath);
        while (!string.IsNullOrEmpty(curDir))
        {
            if (IsForbiddenReparsePoint(curDir))
            {
                throw new ArgumentException(
                    $"output_path parent directory '{curDir}' is a symlink, junction, or reparse point and is not allowed.");
            }
            string? parent = Path.GetDirectoryName(curDir);
            if (string.Equals(parent, curDir, StringComparison.OrdinalIgnoreCase))
                break;
            curDir = parent;
        }

        bool extIsJpeg = ext is ".jpg" or ".jpeg";
        if (string.IsNullOrWhiteSpace(requestedFormat))
        {
            resolvedFormat = extIsJpeg ? "jpeg" : "png";
        }
        else
        {
            string normFormat = NormalizeImageFormat(requestedFormat);
            if (extIsJpeg && normFormat == "png")
            {
                throw new ArgumentException(
                    $"output_path extension '{ext}' contradicts requested format 'png'. Use a '.png' path for PNG or format='jpeg' for JPEG.");
            }
            if (!extIsJpeg && normFormat == "jpeg")
            {
                throw new ArgumentException(
                    $"output_path extension '{ext}' contradicts requested format 'jpeg'. Use a '.jpg'/'.jpeg' path for JPEG or format='png' for PNG.");
            }
            resolvedFormat = normFormat;
        }

        return fullPath;
    }

    public List<MonitorInfoDto> ListMonitors()
    {
        var monitors = new List<MonitorInfoDto>();
        int idx = 0;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                monitors.Add(new MonitorInfoDto
                {
                    Index = idx++,
                    IsPrimary = (mi.dwFlags & MONITORINFOF_PRIMARY) != 0,
                    X = mi.rcMonitor.Left,
                    Y = mi.rcMonitor.Top,
                    Width = mi.rcMonitor.Width,
                    Height = mi.rcMonitor.Height
                });
            }
            return true;
        }, IntPtr.Zero);
        return monitors;
    }

    internal static (Rectangle? CropRect, RECT OriginRect) ComputeWgcCropAndOrigin(Size bmpSize, RECT winRect, RECT extRect)
    {
        if (Math.Abs(bmpSize.Width - extRect.Width) <= 2 && Math.Abs(bmpSize.Height - extRect.Height) <= 2)
        {
            return (null, extRect);
        }

        if (Math.Abs(bmpSize.Width - winRect.Width) <= 2 && Math.Abs(bmpSize.Height - winRect.Height) <= 2)
        {
            int cropX = Math.Clamp(extRect.Left - winRect.Left, 0, Math.Max(0, bmpSize.Width - 1));
            int cropY = Math.Clamp(extRect.Top - winRect.Top, 0, Math.Max(0, bmpSize.Height - 1));
            int cropW = Math.Clamp(extRect.Width, 1, bmpSize.Width - cropX);
            int cropH = Math.Clamp(extRect.Height, 1, bmpSize.Height - cropY);

            if (cropX > 0 || cropY > 0 || cropW < bmpSize.Width || cropH < bmpSize.Height)
            {
                return (new Rectangle(cropX, cropY, cropW, cropH), extRect);
            }
            return (null, extRect);
        }

        // Fallback: preserve alignment with captured bitmap origin rather than pairing uncropped pixels with shifted extRect.
        var fallbackOrigin = new RECT
        {
            Left = winRect.Left,
            Top = winRect.Top,
            Right = winRect.Left + bmpSize.Width,
            Bottom = winRect.Top + bmpSize.Height
        };
        return (null, fallbackOrigin);
    }

    /// <summary>
    /// Computes WGC crop rectangle (in bitmap pixels) and the physical screen bounding box (OriginRect)
    /// so DPI-virtualized or resolution-scaled windows map bitmap pixels back to accurate physical screen coordinates.
    /// </summary>
    internal static (Rectangle? CropRect, RECT PhysicalOriginRect) ComputeWgcCropAndPhysicalOrigin(
        Size bmpSize,
        RECT winRect,
        RECT extRect)
    {
        if (Math.Abs(bmpSize.Width - extRect.Width) <= 2 && Math.Abs(bmpSize.Height - extRect.Height) <= 2)
        {
            return (null, extRect);
        }

        if (Math.Abs(bmpSize.Width - winRect.Width) <= 2 && Math.Abs(bmpSize.Height - winRect.Height) <= 2)
        {
            int cropX = Math.Clamp(extRect.Left - winRect.Left, 0, Math.Max(0, bmpSize.Width - 1));
            int cropY = Math.Clamp(extRect.Top - winRect.Top, 0, Math.Max(0, bmpSize.Height - 1));
            int cropW = Math.Clamp(extRect.Width, 1, bmpSize.Width - cropX);
            int cropH = Math.Clamp(extRect.Height, 1, bmpSize.Height - cropY);

            if (cropX > 0 || cropY > 0 || cropW < bmpSize.Width || cropH < bmpSize.Height)
            {
                return (new Rectangle(cropX, cropY, cropW, cropH), extRect);
            }
            return (null, extRect);
        }

        // Scaled / DPI-virtualized bitmap: check if bitmap proportionally includes DWM invisible border (winRect vs extRect).
        bool hasBorder = winRect.Width > 0 && winRect.Height > 0 && extRect.Width > 0 && extRect.Height > 0 &&
                         (winRect.Left != extRect.Left || winRect.Top != extRect.Top ||
                          winRect.Width != extRect.Width || winRect.Height != extRect.Height);

        if (hasBorder)
        {
            double ratioWinX = bmpSize.Width / (double)winRect.Width;
            double ratioWinY = bmpSize.Height / (double)winRect.Height;
            double ratioExtX = bmpSize.Width / (double)extRect.Width;
            double ratioExtY = bmpSize.Height / (double)extRect.Height;

            double winAspectErr = Math.Abs(ratioWinX - ratioWinY) / Math.Max(0.001, Math.Max(ratioWinX, ratioWinY));
            double extAspectErr = Math.Abs(ratioExtX - ratioExtY) / Math.Max(0.001, Math.Max(ratioExtX, ratioExtY));

            if (winAspectErr < extAspectErr && winAspectErr < 0.03)
            {
                int cropX = Math.Clamp((int)Math.Round((extRect.Left - winRect.Left) * ratioWinX), 0, Math.Max(0, bmpSize.Width - 1));
                int cropY = Math.Clamp((int)Math.Round((extRect.Top - winRect.Top) * ratioWinY), 0, Math.Max(0, bmpSize.Height - 1));
                int cropW = Math.Clamp((int)Math.Round(extRect.Width * ratioWinX), 1, bmpSize.Width - cropX);
                int cropH = Math.Clamp((int)Math.Round(extRect.Height * ratioWinY), 1, bmpSize.Height - cropY);
                if (cropX > 0 || cropY > 0 || cropW < bmpSize.Width || cropH < bmpSize.Height)
                {
                    return (new Rectangle(cropX, cropY, cropW, cropH), extRect);
                }
            }
        }

        // Default for scaled/DPI-virtualized WGC surface: map full captured bitmap to the physical visible window bounds.
        RECT physOrigin = (extRect.Width > 0 && extRect.Height > 0) ? extRect : winRect;
        return (null, physOrigin);
    }

    private static uint GetMonitorEffectiveDpi(IntPtr hwnd)
    {
        try
        {
            IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX >= 72)
            {
                return dpiX;
            }
        }
        catch { }
        return 96;
    }

    private static Bitmap TryTrimDpiVirtualizedPrintWindow(IntPtr hwnd, Bitmap cropped)
    {
        try
        {
            uint winDpi = GetDpiForWindow(hwnd);
            uint monDpi = GetMonitorEffectiveDpi(hwnd);
            if (winDpi < 72 || monDpi <= winDpi)
                return cropped;

            int logicalW = (int)Math.Round(cropped.Width * (double)winDpi / monDpi);
            int logicalH = (int)Math.Round(cropped.Height * (double)winDpi / monDpi);
            if (logicalW < 16 || logicalH < 16 || logicalW >= cropped.Width - 4 || logicalH >= cropped.Height - 4)
                return cropped;

            // Check whether PrintWindow only painted the top-left logical rect leaving right/bottom margins blank.
            bool rightBlank = IsSubRectBlank(cropped, logicalW + 2, 0, cropped.Width - logicalW - 2, cropped.Height);
            bool bottomBlank = IsSubRectBlank(cropped, 0, logicalH + 2, cropped.Width, cropped.Height - logicalH - 2);
            if (!rightBlank || !bottomBlank)
                return cropped;

            bool logicalBlank = IsSubRectBlank(cropped, 0, 0, logicalW, logicalH);
            if (logicalBlank)
                return cropped;

            var trimmed = cropped.Clone(new Rectangle(0, 0, logicalW, logicalH), PixelFormat.Format32bppArgb);
            cropped.Dispose();
            return trimmed;
        }
        catch
        {
            return cropped;
        }
    }

    private static unsafe bool IsSubRectBlank(Bitmap bmp, int rx, int ry, int rw, int rh)
    {
        if (rw <= 0 || rh <= 0 || rx < 0 || ry < 0 || rx + rw > bmp.Width || ry + rh > bmp.Height)
            return true;

        var bd = bmp.LockBits(new Rectangle(rx, ry, rw, rh), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var analysis = AnalyzeRawBgraBuffer(bd.Scan0, rw, rh, bd.Stride);
            return analysis.IsAllTransparent || analysis.IsAllBlack;
        }
        finally
        {
            bmp.UnlockBits(bd);
        }
    }

    private sealed class RawCaptureResult
    {
        public Bitmap? Bitmap { get; init; }
        public BgraFrame? BgraFrame { get; init; }
        public RECT OriginRect { get; init; }
        public RECT VisibleBounds { get; init; }
        public string Method { get; init; } = "none";
        public bool OccludedFallback { get; init; }
        public bool ScreenCurtainActive { get; init; }
        public ScreenCurtainInfo? ScreenCurtain { get; init; }
        public List<string> Warnings { get; init; } = new();
    }

    private (bool AnyOccluded, bool FullyOccluded, bool HitScreenCurtain, ScreenCurtainInfo? CurtainInfo, string OccluderDescription)
        ProbeWindowOcclusion(IntPtr hwnd, RECT extRect)
    {
        long targetId = hwnd.ToInt64();
        int w = extRect.Width;
        int h = extRect.Height;
        if (w <= 0 || h <= 0)
            return (false, false, false, null, "");

        int insetX = Math.Clamp(w / 6, 1, Math.Max(1, w / 2 - 1));
        int insetY = Math.Clamp(h / 6, 1, Math.Max(1, h / 2 - 1));

        (int X, int Y)[] probes =
        {
            (extRect.Left + w / 2, extRect.Top + h / 2),
            (extRect.Left + insetX, extRect.Top + insetY),
            (extRect.Right - insetX, extRect.Top + insetY),
            (extRect.Left + insetX, extRect.Bottom - insetY),
            (extRect.Right - insetX, extRect.Bottom - insetY)
        };

        int occludedCount = 0;
        bool hitCurtain = false;
        ScreenCurtainInfo? curtainInfo = null;
        string occluderDesc = "";

        foreach (var (px, py) in probes)
        {
            var occ = _windowManager.InspectPointOcclusion(targetId, px, py);
            if (occ.IsScreenCurtain)
            {
                hitCurtain = true;
                curtainInfo ??= occ.ScreenCurtain;
                occludedCount++;
                if (string.IsNullOrEmpty(occluderDesc))
                    occluderDesc = $"Screen Curtain ({occ.ActualProcessName}, hwnd={occ.ActualWindowId})";
            }
            else if (!occ.IsTarget)
            {
                occludedCount++;
                if (string.IsNullOrEmpty(occluderDesc))
                {
                    string proc = string.IsNullOrWhiteSpace(occ.ActualProcessName) ? "" : $", process='{occ.ActualProcessName}'";
                    occluderDesc = $"window id={occ.ActualWindowId} ('{occ.ActualTitle}'{proc})";
                }
            }
        }

        return (occludedCount > 0, occludedCount == probes.Length, hitCurtain, curtainInfo, occluderDesc);
    }

    /// <summary>
    /// Captures full physical-resolution visible bitmap of a window using 3-tier fallback:
    /// 1) Windows.Graphics.Capture (WGC - works for DirectX/Vulkan/OpenGL games & occluded windows)
    /// 2) PrintWindow(PW_RENDERFULLCONTENT) (occluded-safe Win32/Electron/UWP)
    /// 3) CopyFromScreen (visible screen fallback, guarded against Screen Curtain and occluding windows)
    /// </summary>
    private async Task<RawCaptureResult> CaptureRawWindowBitmapAsync(
        IntPtr hwnd,
        bool preferWgc = true,
        bool? isOccluded = null,
        bool? screenCurtainActive = null,
        bool allowOccludedScreenFallback = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var warnings = new List<string>();

        if (!IsWindow(hwnd) || IsIconic(hwnd))
        {
            return new RawCaptureResult { Method = "none", Warnings = warnings };
        }

        if (!GetWindowRect(hwnd, out RECT winRect) || winRect.Width <= 0 || winRect.Height <= 0)
        {
            return new RawCaptureResult { Method = "none", Warnings = warnings };
        }

        RECT extRect = WindowManager.GetVisibleBounds(hwnd);
        if (extRect.Width <= 0 || extRect.Height <= 0)
            extRect = winRect;

        int cropX = Math.Clamp(extRect.Left - winRect.Left, 0, Math.Max(0, winRect.Width - 1));
        int cropY = Math.Clamp(extRect.Top - winRect.Top, 0, Math.Max(0, winRect.Height - 1));
        int cropW = Math.Clamp(extRect.Width, 1, winRect.Width - cropX);
        int cropH = Math.Clamp(extRect.Height, 1, winRect.Height - cropY);

        ScreenCurtainInfo? curtainInfo = screenCurtainActive.HasValue ? null : _windowManager.DetectScreenCurtain(hwnd.ToInt64());
        bool curtainOn = screenCurtainActive ?? (curtainInfo != null);

        Bitmap? uniformWgcFallback = null;
        BgraFrame? uniformWgcFrame = null;
        RECT uniformWgcOrigin = extRect;
        Bitmap? uniformPwFallback = null;

        // Tier 1: Windows.Graphics.Capture (WGC)
        if (preferWgc && _wgc.IsSupported)
        {
            var captured = await _wgc.TryCaptureWindowBgraAsync(hwnd, region: null, afterSerial: 0, ct: ct).ConfigureAwait(false);
            if (captured.HasValue)
            {
                BgraFrame wgcFrame = captured.Value.Frame;
                var (cropRect, originRect) = ComputeWgcCropAndPhysicalOrigin(
                    new Size(wgcFrame.Width, wgcFrame.Height), winRect, extRect);
                if (cropRect.HasValue)
                {
                    wgcFrame = CropBgraFrame(wgcFrame, cropRect.Value);
                }

                var analysis = AnalyzeBgraFrameBlank(wgcFrame);
                if (!analysis.IsAllTransparent && !analysis.IsUniformColor)
                {
                    Bitmap candidate = wgcFrame.ToBitmap();
                    return new RawCaptureResult
                    {
                        Bitmap = candidate,
                        BgraFrame = wgcFrame,
                        OriginRect = originRect,
                        VisibleBounds = extRect,
                        Method = "wgc",
                        ScreenCurtainActive = curtainOn,
                        ScreenCurtain = curtainInfo,
                        Warnings = warnings
                    };
                }

                if (!analysis.IsAllTransparent)
                {
                    // Could be a genuinely dark loading screen or solid blank canvas; keep as fallback
                    // while trying PrintWindow, and NEVER let an occluded front window overwrite it.
                    uniformWgcFallback = wgcFrame.ToBitmap();
                    uniformWgcFrame = wgcFrame;
                    uniformWgcOrigin = originRect;
                }
            }
        }

        // Tier 2: PrintWindow(PW_RENDERFULLCONTENT)
        if (IsHungAppWindow(hwnd))
        {
            warnings.Add("Skipped PrintWindow because the target window is not responding (hung).");
        }
        else
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                using var fullBmp = new Bitmap(winRect.Width, winRect.Height, PixelFormat.Format32bppArgb);
                bool pwOk;
                using (var g = Graphics.FromImage(fullBmp))
                {
                    IntPtr hdc = g.GetHdc();
                    try { pwOk = PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT); }
                    finally { g.ReleaseHdc(hdc); }
                }

                if (pwOk)
                {
                    Bitmap cropped = fullBmp.Clone(new Rectangle(cropX, cropY, cropW, cropH), PixelFormat.Format32bppArgb);
                    try
                    {
                        cropped = TryTrimDpiVirtualizedPrintWindow(hwnd, cropped);
                        var analysis = AnalyzeBitmapBlank(cropped);
                        if (!analysis.IsAllTransparent && !analysis.IsUniformColor)
                        {
                            uniformWgcFallback?.Dispose();
                            uniformPwFallback?.Dispose();
                            return new RawCaptureResult
                            {
                                Bitmap = cropped,
                                OriginRect = extRect,
                                VisibleBounds = extRect,
                                Method = "print_window",
                                ScreenCurtainActive = curtainOn,
                                ScreenCurtain = curtainInfo,
                                Warnings = warnings
                            };
                        }
                        if (!analysis.IsAllTransparent && analysis.IsUniformColor && uniformPwFallback == null)
                        {
                            uniformPwFallback = cropped;
                        }
                        else
                        {
                            cropped.Dispose();
                        }
                    }
                    catch
                    {
                        if (!ReferenceEquals(cropped, uniformPwFallback))
                            cropped.Dispose();
                        throw;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                uniformWgcFallback?.Dispose();
                uniformPwFallback?.Dispose();
                throw;
            }
            catch { }
        }

        // Pre-Tier-3 Safety Gate: NEVER run CopyFromScreen under Screen Curtain or clobber dark/uniform WGC when occluded.
        bool anyOccluded;
        bool fullyOccluded;
        string occluderDesc = "";

        if (curtainOn)
        {
            anyOccluded = true;
            fullyOccluded = true;
        }
        else if (isOccluded.HasValue)
        {
            anyOccluded = isOccluded.Value;
            fullyOccluded = isOccluded.Value;
            occluderDesc = "another window";
        }
        else
        {
            var probe = ProbeWindowOcclusion(hwnd, extRect);
            anyOccluded = probe.AnyOccluded;
            fullyOccluded = probe.FullyOccluded;
            occluderDesc = probe.OccluderDescription;
            if (probe.HitScreenCurtain)
            {
                curtainOn = true;
                curtainInfo ??= probe.CurtainInfo;
            }
        }

        if (curtainOn)
        {
            if (uniformWgcFallback != null)
            {
                uniformPwFallback?.Dispose();
                warnings.Add(
                    "Screen Curtain is active; skipped Tier-3 screen_fallback (which would capture the black privacy curtain) and preserved the WGC frame.");
                return new RawCaptureResult
                {
                    Bitmap = uniformWgcFallback,
                    BgraFrame = uniformWgcFrame,
                    OriginRect = uniformWgcOrigin,
                    VisibleBounds = extRect,
                    Method = "wgc",
                    ScreenCurtainActive = true,
                    ScreenCurtain = curtainInfo,
                    Warnings = warnings
                };
            }
            if (uniformPwFallback != null)
            {
                warnings.Add(
                    "Screen Curtain is active; skipped Tier-3 screen_fallback (which would capture the black privacy curtain) and preserved the PrintWindow frame.");
                return new RawCaptureResult
                {
                    Bitmap = uniformPwFallback,
                    OriginRect = extRect,
                    VisibleBounds = extRect,
                    Method = "print_window",
                    ScreenCurtainActive = true,
                    ScreenCurtain = curtainInfo,
                    Warnings = warnings
                };
            }

            warnings.Add(
                "Window capture failed: WGC and PrintWindow returned no usable frame, and Tier-3 screen_fallback was skipped because Screen Curtain is active (CopyFromScreen would only capture the black privacy curtain).");
            return new RawCaptureResult
            {
                Bitmap = null,
                OriginRect = extRect,
                VisibleBounds = extRect,
                Method = "blocked_screen_curtain",
                ScreenCurtainActive = true,
                ScreenCurtain = curtainInfo,
                Warnings = warnings
            };
        }

        if (uniformWgcFallback != null && anyOccluded)
        {
            uniformPwFallback?.Dispose();
            warnings.Add(
                $"Target window is occluded by {(string.IsNullOrEmpty(occluderDesc) ? "another window" : occluderDesc)}; preserved WGC frame instead of running Tier-3 screen_fallback so the occluding window is not captured.");
            return new RawCaptureResult
            {
                Bitmap = uniformWgcFallback,
                BgraFrame = uniformWgcFrame,
                OriginRect = uniformWgcOrigin,
                VisibleBounds = extRect,
                Method = "wgc",
                OccludedFallback = false,
                ScreenCurtainActive = false,
                ScreenCurtain = null,
                Warnings = warnings
            };
        }

        if (uniformPwFallback != null && anyOccluded)
        {
            warnings.Add(
                $"Target window is occluded by {(string.IsNullOrEmpty(occluderDesc) ? "another window" : occluderDesc)}; preserved PrintWindow frame instead of running Tier-3 screen_fallback so the occluding window is not captured.");
            return new RawCaptureResult
            {
                Bitmap = uniformPwFallback,
                OriginRect = extRect,
                VisibleBounds = extRect,
                Method = "print_window",
                OccludedFallback = false,
                ScreenCurtainActive = false,
                ScreenCurtain = null,
                Warnings = warnings
            };
        }

        if (fullyOccluded && !allowOccludedScreenFallback)
        {
            uniformWgcFallback?.Dispose();
            uniformPwFallback?.Dispose();
            warnings.Add(
                $"Window {hwnd.ToInt64()} is occluded by {(string.IsNullOrEmpty(occluderDesc) ? "another window" : occluderDesc)} and both non-intrusive WGC and PrintWindow capture failed; skipped Tier-3 screen_fallback to avoid returning pixels/OCR from the occluding window. Call computer_activate_window to bring the window to the front and retry.");
            return new RawCaptureResult
            {
                Bitmap = null,
                OriginRect = extRect,
                VisibleBounds = extRect,
                Method = "blocked_occluded",
                OccludedFallback = true,
                ScreenCurtainActive = false,
                ScreenCurtain = null,
                Warnings = warnings
            };
        }

        // Tier 3: Screen region fallback (window is unoccluded, partially occluded, or explicitly allowed)
        Bitmap? fallback = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            fallback = new Bitmap(extRect.Width, extRect.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(fallback))
            {
                g.CopyFromScreen(extRect.Left, extRect.Top, 0, 0, new Size(extRect.Width, extRect.Height), CopyPixelOperation.SourceCopy);
            }

            var analysis = AnalyzeBitmapBlank(fallback);
            if (uniformWgcFallback != null || uniformPwFallback != null)
            {
                if (!analysis.IsAllTransparent && !analysis.IsUniformColor)
                {
                    uniformWgcFallback?.Dispose();
                    uniformWgcFallback = null;
                    uniformPwFallback?.Dispose();
                    uniformPwFallback = null;
                }
                else
                {
                    fallback.Dispose();
                    fallback = null;
                    if (uniformWgcFallback != null)
                    {
                        uniformPwFallback?.Dispose();
                        return new RawCaptureResult
                        {
                            Bitmap = uniformWgcFallback,
                            BgraFrame = uniformWgcFrame,
                            OriginRect = uniformWgcOrigin,
                            VisibleBounds = extRect,
                            Method = "wgc",
                            ScreenCurtainActive = false,
                            ScreenCurtain = null,
                            Warnings = warnings
                        };
                    }
                    return new RawCaptureResult
                    {
                        Bitmap = uniformPwFallback,
                        OriginRect = extRect,
                        VisibleBounds = extRect,
                        Method = "print_window",
                        ScreenCurtainActive = false,
                        ScreenCurtain = null,
                        Warnings = warnings
                    };
                }
            }

            if (anyOccluded)
            {
                warnings.Add(
                    $"Tier-3 screen_fallback was used while the target window was occluded by {(string.IsNullOrEmpty(occluderDesc) ? "another window" : occluderDesc)}. Pixels and OCR in occluded areas may belong to the occluding window rather than the target window.");
            }
            else
            {
                warnings.Add("Captured via Tier-3 screen_fallback because WGC and PrintWindow returned no usable frame.");
            }

            var resultBmp = fallback;
            fallback = null;
            return new RawCaptureResult
            {
                Bitmap = resultBmp,
                OriginRect = extRect,
                VisibleBounds = extRect,
                Method = "screen_fallback",
                OccludedFallback = anyOccluded,
                ScreenCurtainActive = false,
                ScreenCurtain = null,
                Warnings = warnings
            };
        }
        catch (OperationCanceledException)
        {
            fallback?.Dispose();
            uniformWgcFallback?.Dispose();
            uniformPwFallback?.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            fallback?.Dispose();
            if (uniformWgcFallback != null)
            {
                uniformPwFallback?.Dispose();
                return new RawCaptureResult
                {
                    Bitmap = uniformWgcFallback,
                    BgraFrame = uniformWgcFrame,
                    OriginRect = uniformWgcOrigin,
                    VisibleBounds = extRect,
                    Method = "wgc",
                    ScreenCurtainActive = false,
                    ScreenCurtain = null,
                    Warnings = warnings
                };
            }
            if (uniformPwFallback != null)
            {
                return new RawCaptureResult
                {
                    Bitmap = uniformPwFallback,
                    OriginRect = extRect,
                    VisibleBounds = extRect,
                    Method = "print_window",
                    ScreenCurtainActive = false,
                    ScreenCurtain = null,
                    Warnings = warnings
                };
            }
            warnings.Add($"Tier-3 screen_fallback failed: {ex.Message}");
            return new RawCaptureResult
            {
                Bitmap = null,
                OriginRect = extRect,
                VisibleBounds = extRect,
                Method = "failed",
                ScreenCurtainActive = false,
                ScreenCurtain = null,
                Warnings = warnings
            };
        }
    }

    public async Task<(ScreenshotInfo? Info, CachedScreenshot? Cached)> CaptureWindowAsync(
        WindowInfo win,
        SessionState state,
        int maxWidth = DefaultWindowMaxWidth,
        int zIndex = 0,
        bool isPopup = false,
        IReadOnlyList<CachedElement>? annotateElements = null,
        string? outputPath = null,
        bool preferWgc = true,
        string? format = null,
        int quality = 85,
        bool preserveLosslessForOcr = false,
        CancellationToken ct = default,
        bool? isOccluded = null,
        bool? screenCurtainActive = null,
        bool allowOccludedScreenFallback = false,
        PixelRect? cropRegion = null,
        bool persistToDisk = true)
    {
        // Validate output_path and format early before spending time on capture.
        string? resolvedOutputPath = null;
        string resolvedFormat;
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            resolvedOutputPath = ValidateAndResolveOutputPath(outputPath, format, out resolvedFormat);
        }
        else
        {
            resolvedFormat = NormalizeImageFormat(format);
        }

        LastCaptureWarning = null;
        IntPtr hwnd = new(win.Id);
        var raw = await CaptureRawWindowBitmapAsync(
            hwnd, preferWgc, isOccluded, screenCurtainActive, allowOccludedScreenFallback, ct).ConfigureAwait(false);

        if (raw.Bitmap == null)
        {
            LastCaptureWarning = raw.Warnings.Count > 0 ? string.Join(" ", raw.Warnings) : null;
            return (null, null);
        }

        Bitmap cropped = raw.Bitmap;
        try
        {
            BgraFrame? baselineFrame = !isPopup ? (raw.BgraFrame ?? BgraFrame.FromBitmap(cropped)) : null;

            int originX = raw.OriginRect.Left;
            int originY = raw.OriginRect.Top;
            int physW = raw.OriginRect.Width > 0 ? raw.OriginRect.Width : cropped.Width;
            int physH = raw.OriginRect.Height > 0 ? raw.OriginRect.Height : cropped.Height;

            if (cropRegion.HasValue)
            {
                var cr = cropRegion.Value;
                if (cr.X < 0 || cr.Y < 0 || cr.Width <= 0 || cr.Height <= 0 ||
                    cr.X + cr.Width > physW || cr.Y + cr.Height > physH)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.InvalidArgument,
                        "get_window_state",
                        "none",
                        $"Region ({cr.X},{cr.Y},{cr.Width}x{cr.Height}) must fit within the {physW}x{physH} window frame.");
                }

                double fullScaleX = physW / (double)cropped.Width;
                double fullScaleY = physH / (double)cropped.Height;
                int bx = Math.Clamp((int)Math.Round(cr.X / fullScaleX), 0, cropped.Width - 1);
                int by = Math.Clamp((int)Math.Round(cr.Y / fullScaleY), 0, cropped.Height - 1);
                int bw = Math.Clamp((int)Math.Round(cr.Width / fullScaleX), 1, cropped.Width - bx);
                int bh = Math.Clamp((int)Math.Round(cr.Height / fullScaleY), 1, cropped.Height - by);

                var sub = raw.BgraFrame != null
                    ? raw.BgraFrame.ToBitmap(new PixelRect(bx, by, bw, bh))
                    : cropped.Clone(new Rectangle(bx, by, bw, bh), PixelFormat.Format32bppArgb);
                cropped.Dispose();
                cropped = sub;

                originX = raw.OriginRect.Left + (int)Math.Round(bx * fullScaleX);
                originY = raw.OriginRect.Top + (int)Math.Round(by * fullScaleY);
                physW = Math.Max(1, (int)Math.Round(bw * fullScaleX));
                physH = Math.Max(1, (int)Math.Round(bh * fullScaleY));
            }

            if (maxWidth > 0 && cropped.Width > maxWidth)
            {
                int newW = maxWidth;
                int newH = Math.Max(1, (int)Math.Round(cropped.Height * (newW / (double)cropped.Width)));
                var resized = ResizeBitmap(cropped, newW, newH);
                cropped.Dispose();
                cropped = resized;
            }

            double scaleX = physW / (double)cropped.Width;
            double scaleY = physH / (double)cropped.Height;

            bool willAnnotate = annotateElements != null && annotateElements.Count > 0;
            byte[]? preAnnotateLosslessPng = null;
            if (preserveLosslessForOcr && willAnnotate)
            {
                // Capture clean unannotated lossless PNG BEFORE drawing Set-of-Marks badges so OCR never reads red numbers.
                (preAnnotateLosslessPng, _, _) = EncodeBitmap(cropped, "png", 100);
            }

            if (willAnnotate)
            {
                DrawSetOfMarks(cropped, annotateElements!, originX, originY, scaleX, scaleY);
            }

            LastCaptureWarning = raw.Warnings.Count > 0 ? string.Join(" ", raw.Warnings) : null;

            return SaveAndRegister(
                cropped, state, win.Id, originX, originY, physW, physH,
                raw.VisibleBounds.Width, raw.VisibleBounds.Height,
                zIndex, cropRegion.HasValue ? $"{raw.Method}_region" : raw.Method, isPopup, resolvedOutputPath, resolvedFormat, quality,
                preserveLosslessForOcr, preAnnotateLosslessPng,
                raw.OccludedFallback, raw.ScreenCurtainActive, raw.Warnings,
                windowOriginX: raw.VisibleBounds.Left, windowOriginY: raw.VisibleBounds.Top,
                baselineFrame: baselineFrame,
                persistToDisk: persistToDisk);
        }
        finally
        {
            cropped.Dispose();
        }
    }

    internal static (int TargetWidth, int TargetHeight) ComputeRegionTargetSize(
        int regionWidth,
        int regionHeight,
        double zoom,
        int maxDimension = MaxRegionDimension)
    {
        int safeW = Math.Max(1, regionWidth);
        int safeH = Math.Max(1, regionHeight);
        double clampedZoom = double.IsFinite(zoom) ? Math.Clamp(zoom, 0.5, 4.0) : 2.0;

        // Uniform aspect-preserving scale capped so neither axis exceeds maxDimension.
        double maxScale = Math.Min(maxDimension / (double)safeW, maxDimension / (double)safeH);
        double effectiveScale = Math.Min(clampedZoom, maxScale);

        int targetW = Math.Max(1, (int)Math.Round(safeW * effectiveScale));
        int targetH = Math.Max(1, (int)Math.Round(safeH * effectiveScale));
        return (targetW, targetH);
    }

    /// <summary>
    /// Captures a specific region of a window at full native resolution, optionally upscales it (zoom),
    /// registers its exact screenshot_id mapping for clicking, and runs native Korean/English Windows OCR.
    /// Ideal for game HUDs, minimaps, HP/MP bars, dialogue boxes, item tooltips, and small UI areas.
    /// </summary>
    public async Task<RegionInspectResult> CaptureRegionAsync(
        WindowInfo win,
        SessionState state,
        string? regionPreset = null,
        double? x = null,
        double? y = null,
        double? width = null,
        double? height = null,
        double zoom = 2.0,
        bool includeOcr = true,
        bool preferWgc = true,
        string? format = null,
        int quality = 85,
        CancellationToken ct = default,
        string? ocrLanguage = null,
        bool? isOccluded = null,
        bool? screenCurtainActive = null,
        bool allowOccludedScreenFallback = false,
        bool persistToDisk = true)
    {
        string resolvedFormat = NormalizeImageFormat(format);

        // Validate region arguments before capturing so invalid presets / partial coords fail fast.
        ResolveRegionRect(1000, 1000, regionPreset, x, y, width, height);

        IntPtr hwnd = new(win.Id);
        var raw = await CaptureRawWindowBitmapAsync(
            hwnd, preferWgc, isOccluded, screenCurtainActive, allowOccludedScreenFallback, ct).ConfigureAwait(false);

        if (raw.Bitmap == null)
        {
            string reason = raw.Warnings.Count > 0
                ? string.Join(" ", raw.Warnings)
                : $"Failed to capture window {win.Id} ('{win.Title}') for region inspection.";
            throw new InvalidOperationException(reason);
        }

        var fullBmp = raw.Bitmap;
        try
        {
            int fw = fullBmp.Width;
            int fh = fullBmp.Height;
            int fullPhysW = raw.OriginRect.Width > 0 ? raw.OriginRect.Width : fw;
            int fullPhysH = raw.OriginRect.Height > 0 ? raw.OriginRect.Height : fh;
            double fullScaleX = fullPhysW / (double)fw;
            double fullScaleY = fullPhysH / (double)fh;

            var (rx, ry, rw, rh, label) = ResolveRegionRect(fw, fh, regionPreset, x, y, width, height, fullScaleX, fullScaleY);

            using var regionBmp = raw.BgraFrame != null
                ? raw.BgraFrame.ToBitmap(new PixelRect(rx, ry, rw, rh))
                : fullBmp.Clone(new Rectangle(rx, ry, rw, rh), PixelFormat.Format32bppArgb);

            var (targetW, targetH) = ComputeRegionTargetSize(rw, rh, zoom, MaxRegionDimension);
            Bitmap outputBmp = (targetW != rw || targetH != rh)
                ? ResizeBitmap(regionBmp, targetW, targetH)
                : regionBmp;

            try
            {
                int originX = raw.OriginRect.Left + (int)Math.Round(rx * fullScaleX);
                int originY = raw.OriginRect.Top + (int)Math.Round(ry * fullScaleY);
                int regionPhysW = Math.Max(1, (int)Math.Round(rw * fullScaleX));
                int regionPhysH = Math.Max(1, (int)Math.Round(rh * fullScaleY));

                var warnings = new List<string>(raw.Warnings);
                if (raw.ScreenCurtainActive && warnings.All(w => !w.Contains("Screen Curtain", StringComparison.OrdinalIgnoreCase)))
                {
                    warnings.Add(
                        "Screen Curtain is active; region was captured privately via WGC/PrintWindow without disabling Screen Curtain.");
                }

                var baselineFrame = raw.BgraFrame ?? BgraFrame.FromBitmap(fullBmp);

                var (info, cached) = SaveAndRegister(
                    outputBmp, state, win.Id, originX, originY, regionPhysW, regionPhysH,
                    raw.VisibleBounds.Width, raw.VisibleBounds.Height,
                    zIndex: 0, captureMethod: $"{raw.Method}_region", isPopup: false, resolvedOutputPath: null,
                    resolvedFormat: resolvedFormat, quality: quality, preserveLosslessForOcr: includeOcr,
                    precomputedLosslessPngBytes: null,
                    occludedFallback: raw.OccludedFallback, screenCurtainActive: raw.ScreenCurtainActive,
                    warnings: warnings,
                    windowOriginX: raw.VisibleBounds.Left, windowOriginY: raw.VisibleBounds.Top,
                    baselineFrame: baselineFrame,
                    persistToDisk: persistToDisk);

                state.RegisterScreenshot(cached);

                List<OcrLineInfo>? ocrLines = null;
                string? ocrText = null;
                string? usedOcrLang = null;
                byte[]? ocrSource = info.LosslessPngBytes ?? info.ImageBytes;
                if (includeOcr && ocrSource != null)
                {
                    var ocrRes = await RunWindowsOcrDetailedAsync(ocrSource, ocrLanguage, info.Id, ct).ConfigureAwait(false);
                    ocrLines = ocrRes.Lines;
                    usedOcrLang = ocrRes.Language;
                    if (ocrLines.Count > 0)
                        ocrText = string.Join("\n", ocrLines.Select(l => l.Text));
                    if (!string.IsNullOrWhiteSpace(ocrRes.Warning))
                        warnings.Add(ocrRes.Warning);
                }

                info.Warnings = warnings.Count > 0 ? warnings : null;

                return new RegionInspectResult
                {
                    Status = "ok",
                    Window = win,
                    Region = label,
                    Screenshot = info,
                    Ocr = ocrLines,
                    OcrText = ocrText,
                    OcrLanguage = usedOcrLang,
                    ScreenCurtain = raw.ScreenCurtain,
                    ScreenCurtainActive = raw.ScreenCurtainActive,
                    Warnings = warnings.Count > 0 ? warnings : null
                };
            }
            finally
            {
                if (!ReferenceEquals(outputBmp, regionBmp))
                    outputBmp.Dispose();
            }
        }
        finally
        {
            fullBmp.Dispose();
        }
    }

    internal static (int X, int Y, int W, int H, string Label) ResolveRegionRect(
        int fw,
        int fh,
        string? preset,
        double? x,
        double? y,
        double? w,
        double? h,
        double fullScaleX = 1.0,
        double fullScaleY = 1.0)
    {
        bool anyCustom = x.HasValue || y.HasValue || w.HasValue || h.HasValue;
        bool allCustom = x.HasValue && y.HasValue && w.HasValue && h.HasValue;

        if (anyCustom && !allCustom)
        {
            throw new ArgumentException(
                "Partial custom region coordinates provided. Provide all four of x, y, width, and height, or omit them and specify a valid 'region' preset.");
        }

        if (allCustom)
        {
            if (!double.IsFinite(x!.Value) || !double.IsFinite(y!.Value) ||
                !double.IsFinite(w!.Value) || !double.IsFinite(h!.Value))
            {
                throw new ArgumentException("Custom region coordinates x, y, width, and height must be finite numbers.");
            }

            if (x.Value < 0 || y.Value < 0 || w.Value <= 0 || h.Value <= 0)
            {
                throw new ArgumentException("Custom region requires x >= 0, y >= 0, width > 0, and height > 0.");
            }

            bool normalized = x.Value <= 1.0 && y.Value <= 1.0 && w.Value <= 1.0 && h.Value <= 1.0;
            double sx = fullScaleX > 0 && double.IsFinite(fullScaleX) ? fullScaleX : 1.0;
            double sy = fullScaleY > 0 && double.IsFinite(fullScaleY) ? fullScaleY : 1.0;

            int px = normalized ? (int)Math.Round(x.Value * fw) : (int)Math.Round(x.Value / sx);
            int py = normalized ? (int)Math.Round(y.Value * fh) : (int)Math.Round(y.Value / sy);
            int pw = normalized ? (int)Math.Round(w.Value * fw) : (int)Math.Round(w.Value / sx);
            int ph = normalized ? (int)Math.Round(h.Value * fh) : (int)Math.Round(h.Value / sy);

            px = Math.Clamp(px, 0, Math.Max(0, fw - 1));
            py = Math.Clamp(py, 0, Math.Max(0, fh - 1));
            pw = Math.Clamp(pw, 1, fw - px);
            ph = Math.Clamp(ph, 1, fh - py);
            return (px, py, pw, ph, $"custom({px},{py},{pw}x{ph})");
        }

        string p = string.IsNullOrWhiteSpace(preset)
            ? "center"
            : preset.Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");

        (double nx, double ny, double nw, double nh) = p switch
        {
            "top_left" or "minimap_tl" => (0.0, 0.0, 0.35, 0.35),
            "top_right" or "minimap_tr" => (0.65, 0.0, 0.35, 0.35),
            "bottom_left" or "minimap_bl" => (0.0, 0.65, 0.35, 0.35),
            "bottom_right" or "minimap_br" => (0.65, 0.65, 0.35, 0.35),
            "top" or "hud_top" => (0.0, 0.0, 1.0, 0.28),
            "bottom" or "dialog_bottom" or "subtitle" => (0.05, 0.65, 0.90, 0.34),
            "left" => (0.0, 0.0, 0.45, 1.0),
            "right" => (0.55, 0.0, 0.45, 1.0),
            "center" => (0.20, 0.20, 0.60, 0.60),
            "full" => (0.0, 0.0, 1.0, 1.0),
            _ => throw new ArgumentException(
                $"Unknown region preset '{preset}'. Valid presets: {string.Join(", ", ValidRegionPresets)}.")
        };

        int rx = Math.Clamp((int)Math.Round(nx * fw), 0, Math.Max(0, fw - 1));
        int ry = Math.Clamp((int)Math.Round(ny * fh), 0, Math.Max(0, fh - 1));
        int rw = Math.Clamp((int)Math.Round(nw * fw), 1, fw - rx);
        int rh = Math.Clamp((int)Math.Round(nh * fh), 1, fh - ry);
        return (rx, ry, rw, rh, p);
    }

    public ScreenshotInfo CaptureDesktop(
        SessionState state,
        int? monitorIndex = null,
        bool drawGrid = false,
        bool drawCursor = true,
        int maxWidth = DefaultDesktopMaxWidth,
        string? outputPath = null,
        string? format = null,
        int quality = 85,
        bool? screenCurtainActive = null)
    {
        string? resolvedOutputPath = null;
        string resolvedFormat;
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            resolvedOutputPath = ValidateAndResolveOutputPath(outputPath, format, out resolvedFormat);
        }
        else
        {
            resolvedFormat = NormalizeImageFormat(format);
        }

        int capX, capY, capW, capH;
        var monitors = ListMonitors();

        if (monitorIndex == -1)
        {
            capX = GetSystemMetrics(SM_XVIRTUALSCREEN);
            capY = GetSystemMetrics(SM_YVIRTUALSCREEN);
            capW = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            capH = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        }
        else if (monitorIndex.HasValue)
        {
            if (monitorIndex.Value < 0 || monitorIndex.Value >= monitors.Count)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(monitorIndex),
                    monitorIndex.Value,
                    $"monitor_index {monitorIndex.Value} is out of range. Valid values: -1 (all monitors) or 0..{Math.Max(0, monitors.Count - 1)} (detected {monitors.Count} monitor(s)).");
            }
            var m = monitors[monitorIndex.Value];
            capX = m.X; capY = m.Y; capW = m.Width; capH = m.Height;
        }
        else
        {
            var primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
            if (primary != null)
            {
                capX = primary.X; capY = primary.Y; capW = primary.Width; capH = primary.Height;
            }
            else
            {
                capX = 0; capY = 0;
                capW = GetSystemMetrics(SM_CXSCREEN);
                capH = GetSystemMetrics(SM_CYSCREEN);
            }
        }

        if (capW <= 0 || capH <= 0)
        {
            throw new InvalidOperationException(
                $"Desktop capture dimensions are invalid ({capW}x{capH}). Ensure a display is attached and the Windows desktop is unlocked.");
        }

        var curtain = screenCurtainActive.HasValue ? null : _windowManager.DetectScreenCurtain();
        bool curtainOn = screenCurtainActive ?? (curtain != null);
        var warnings = new List<string>();
        if (curtainOn)
        {
            warnings.Add(
                "Screen Curtain is active, so full-desktop CopyFromScreen sees the black privacy curtain. Use computer_get_window_state to inspect individual windows privately without disabling Screen Curtain.");
        }

        using var rawBmp = new Bitmap(capW, capH, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(rawBmp);
            g.CopyFromScreen(capX, capY, 0, 0, new Size(capW, capH), CopyPixelOperation.SourceCopy);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Desktop screen capture failed ({ex.Message}). Ensure the Windows desktop is unlocked and the server is running on an interactive desktop (via MCP, not a sandboxed shell).",
                ex);
        }

        Bitmap finalBmp = rawBmp;
        bool ownsFinal = false;
        try
        {
            if (maxWidth > 0 && capW > maxWidth)
            {
                int newW = maxWidth;
                int newH = Math.Max(1, (int)Math.Round(capH * (newW / (double)capW)));
                finalBmp = ResizeBitmap(rawBmp, newW, newH);
                ownsFinal = true;
            }

            double scaleX = capW / (double)finalBmp.Width;
            double scaleY = capH / (double)finalBmp.Height;

            if (drawGrid || drawCursor)
            {
                DrawOptionalOverlay(finalBmp, capX, capY, scaleX, scaleY, drawGrid, drawCursor);
            }

            var (info, cached) = SaveAndRegister(
                finalBmp, state, windowId: 0, capX, capY, capW, capH,
                capW, capH,
                zIndex: 0, captureMethod: "desktop_screen", isPopup: false, resolvedOutputPath: resolvedOutputPath,
                resolvedFormat: resolvedFormat, quality: quality, preserveLosslessForOcr: false,
                precomputedLosslessPngBytes: null,
                occludedFallback: false, screenCurtainActive: curtainOn, warnings: warnings);

            state.RegisterScreenshot(cached);
            return info;
        }
        finally
        {
            if (ownsFinal) finalBmp.Dispose();
        }
    }

    internal static (byte[] Bytes, string MimeType, string Extension) EncodeBitmap(Bitmap bmp, string format = "png", int quality = 85)
    {
        string norm = NormalizeImageFormat(format);
        if (norm == "jpeg")
        {
            var codec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            if (codec != null)
            {
                using var ms = new MemoryStream();
                using var ep = new EncoderParameters(1);
                using var qualityParam = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Math.Clamp(quality, 30, 100));
                ep.Param[0] = qualityParam;
                bmp.Save(ms, codec, ep);
                return (ms.ToArray(), "image/jpeg", ".jpg");
            }
        }

        using var pngMs = new MemoryStream();
        bmp.Save(pngMs, ImageFormat.Png);
        return (pngMs.ToArray(), "image/png", ".png");
    }

    internal static int PruneTempFiles(string directory, int maxRetained = DefaultMaxRetainedTempFiles)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return 0;

        int deleted = 0;
        try
        {
            var files = Directory.EnumerateFiles(directory, "ss_*.*")
                .Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                            f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
                .Select(f => new FileInfo(f))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .ToList();

            foreach (var fi in files.Skip(Math.Max(0, maxRetained)))
            {
                try
                {
                    fi.Delete();
                    deleted++;
                }
                catch { }
            }
        }
        catch { }

        return deleted;
    }

    private static BgraFrame SliceBgraFrame(BgraFrame src, Rectangle rect)
    {
        if (rect.X == 0 && rect.Y == 0 && rect.Width == src.Width && rect.Height == src.Height)
            return src;

        int dstStride = checked(rect.Width * 4);
        byte[] dst = new byte[checked(dstStride * rect.Height)];
        for (int y = 0; y < rect.Height; y++)
        {
            System.Buffer.BlockCopy(src.Pixels, (rect.Y + y) * src.Stride + rect.X * 4, dst, y * dstStride, dstStride);
        }
        return new BgraFrame(rect.Width, rect.Height, dst, dstStride);
    }

    public async Task<ReadPixelsResult> ReadWindowPixelsAsync(
        WindowInfo win,
        SessionState state,
        IReadOnlyList<PixelPoint> points,
        string? screenshotId = null,
        long afterSerial = 0,
        int waitMs = 0,
        bool preferWgc = true,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (points == null || points.Count == 0)
        {
            throw new ComputerUseException(
                ComputerUseErrorCodes.InvalidArgument,
                "read_pixels",
                "none",
                "points must contain at least one {x, y} coordinate.");
        }

        if (!string.IsNullOrWhiteSpace(screenshotId))
        {
            var cached = state.GetScreenshot(screenshotId);
            if (cached == null || cached.WindowId != win.Id)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.Stale,
                    "read_pixels",
                    "none",
                    $"screenshot_id '{screenshotId}' was not found for window {win.Id} or has expired.");
            }
            if (cached.BaselineFrame == null)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.Stale,
                    "read_pixels",
                    "none",
                    $"Baseline pixel buffer for screenshot_id '{screenshotId}' is no longer in memory. Capture a fresh screenshot with computer_get_window_state.");
            }

            int winW = cached.WindowWidth > 0 ? cached.WindowWidth : cached.BaselineFrame.Width;
            int winH = cached.WindowHeight > 0 ? cached.WindowHeight : cached.BaselineFrame.Height;
            double sx = cached.BaselineFrame.Width / (double)winW;
            double sy = cached.BaselineFrame.Height / (double)winH;
            var mappedBase = new PixelPoint[points.Count];
            for (int i = 0; i < points.Count; i++)
            {
                var pt = points[i];
                if (pt.X < 0 || pt.Y < 0 || pt.X >= winW || pt.Y >= winH)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.InvalidArgument,
                        "read_pixels",
                        "none",
                        $"Pixel coordinate ({pt.X}, {pt.Y}) is outside baseline window bounds ({winW}x{winH}).");
                }
                mappedBase[i] = new PixelPoint(
                    Math.Clamp((int)Math.Round(pt.X * sx), 0, cached.BaselineFrame.Width - 1),
                    Math.Clamp((int)Math.Round(pt.Y * sy), 0, cached.BaselineFrame.Height - 1));
            }

            int[] baseColors = cached.BaselineFrame.ReadPixelsRgb(mappedBase);
            return new ReadPixelsResult
            {
                Status = "ok",
                WindowId = win.Id,
                Colors = baseColors,
                HexColors = baseColors.Select(PixelDiff.FormatHexRgb).ToArray(),
                Serial = 0,
                Source = "baseline",
                ScreenshotId = screenshotId
            };
        }

        IntPtr hwnd = new(win.Id);
        if (!IsWindow(hwnd))
        {
            throw new ComputerUseException(
                ComputerUseErrorCodes.NoWindow,
                "read_pixels",
                "none",
                $"Window {win.Id} no longer exists.");
        }
        if (IsIconic(hwnd))
        {
            throw new ComputerUseException(
                ComputerUseErrorCodes.NotReady,
                "read_pixels",
                "none",
                $"Window {win.Id} ('{win.Title}') is minimized. Call computer_activate_window first.");
        }

        if (!GetWindowRect(hwnd, out RECT winRect) || winRect.Width <= 0 || winRect.Height <= 0)
        {
            throw new ComputerUseException(
                ComputerUseErrorCodes.NotReady,
                "read_pixels",
                "none",
                $"Window {win.Id} has no visible area.");
        }

        RECT extRect = WindowManager.GetVisibleBounds(hwnd);
        if (extRect.Width <= 0 || extRect.Height <= 0)
            extRect = winRect;

        // Validate user coordinates against visible window bounds first.
        for (int i = 0; i < points.Count; i++)
        {
            var pt = points[i];
            if (pt.X < 0 || pt.Y < 0 || pt.X >= extRect.Width || pt.Y >= extRect.Height)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.InvalidArgument,
                    "read_pixels",
                    "none",
                    $"Pixel coordinate ({pt.X}, {pt.Y}) is outside visible window bounds ({extRect.Width}x{extRect.Height}).");
            }
        }

        // Fast path: WGC persistent session + D3D11 1x1 GPU staging readback.
        if (preferWgc && _wgc.IsSupported)
        {
            int borderOffsetX = Math.Max(0, extRect.Left - winRect.Left);
            int borderOffsetY = Math.Max(0, extRect.Top - winRect.Top);

            // Try with DWM border offset first; if the WGC surface is borderless/smaller and rejects an edge point,
            // fall back cleanly to zero-offset GPU sampling before abandoning the WGC fast path.
            var translatedPoints = new PixelPoint[points.Count];
            for (int i = 0; i < points.Count; i++)
            {
                translatedPoints[i] = new PixelPoint(points[i].X + borderOffsetX, points[i].Y + borderOffsetY);
            }

            (int[] Colors, int FullWidth, int FullHeight, long Serial)? sampled = null;
            int usedOffsetX = borderOffsetX;
            int usedOffsetY = borderOffsetY;
            try
            {
                sampled = await _wgc.TrySampleWindowPixelsAsync(hwnd, translatedPoints, afterSerial, waitMs, ct).ConfigureAwait(false);
            }
            catch (ComputerUseException ex) when (ex.Code == ComputerUseErrorCodes.InvalidArgument && (borderOffsetX > 0 || borderOffsetY > 0))
            {
                usedOffsetX = 0;
                usedOffsetY = 0;
                try
                {
                    sampled = await _wgc.TrySampleWindowPixelsAsync(hwnd, points, afterSerial, waitMs, ct).ConfigureAwait(false);
                }
                catch (ComputerUseException ex2) when (ex2.Code == ComputerUseErrorCodes.InvalidArgument)
                {
                    sampled = null;
                }
            }
            catch (ComputerUseException ex) when (ex.Code == ComputerUseErrorCodes.InvalidArgument)
            {
                sampled = null;
            }

            if (sampled != null)
            {
                var (cropRect, _) = ComputeWgcCropAndPhysicalOrigin(new Size(sampled.Value.FullWidth, sampled.Value.FullHeight), winRect, extRect);
                int actualOffsetX = cropRect?.X ?? 0;
                int actualOffsetY = cropRect?.Y ?? 0;
                int targetW = cropRect?.Width ?? sampled.Value.FullWidth;
                int targetH = cropRect?.Height ?? sampled.Value.FullHeight;
                bool sizeMatches = Math.Abs(targetW - extRect.Width) <= 2 && Math.Abs(targetH - extRect.Height) <= 2;

                if (actualOffsetX == usedOffsetX && actualOffsetY == usedOffsetY && sizeMatches)
                {
                    return new ReadPixelsResult
                    {
                        Status = "ok",
                        WindowId = win.Id,
                        Colors = sampled.Value.Colors,
                        HexColors = sampled.Value.Colors.Select(PixelDiff.FormatHexRgb).ToArray(),
                        Serial = sampled.Value.Serial,
                        Source = "wgc_gpu"
                    };
                }

                double sx = targetW / (double)Math.Max(1, extRect.Width);
                double sy = targetH / (double)Math.Max(1, extRect.Height);
                var adjusted = new PixelPoint[points.Count];
                for (int i = 0; i < points.Count; i++)
                {
                    int ax = Math.Clamp(actualOffsetX + (int)Math.Round(points[i].X * sx), 0, sampled.Value.FullWidth - 1);
                    int ay = Math.Clamp(actualOffsetY + (int)Math.Round(points[i].Y * sy), 0, sampled.Value.FullHeight - 1);
                    adjusted[i] = new PixelPoint(ax, ay);
                }
                var resampled = await _wgc.TrySampleWindowPixelsAsync(hwnd, adjusted, afterSerial: 0, waitMs: 0, ct).ConfigureAwait(false);
                if (resampled != null)
                {
                    return new ReadPixelsResult
                    {
                        Status = "ok",
                        WindowId = win.Id,
                        Colors = resampled.Value.Colors,
                        HexColors = resampled.Value.Colors.Select(PixelDiff.FormatHexRgb).ToArray(),
                        Serial = resampled.Value.Serial,
                        Source = "wgc_gpu"
                    };
                }
            }
        }

        // Fallback: occluded-safe 3-tier raw bitmap capture (respects Screen Curtain guard).
        var raw = await CaptureRawWindowBitmapAsync(
            hwnd, preferWgc: preferWgc, isOccluded: null, screenCurtainActive: null,
            allowOccludedScreenFallback: false, ct: ct).ConfigureAwait(false);

        if (raw.Bitmap == null)
        {
            string reason = raw.Warnings.Count > 0
                ? string.Join(" ", raw.Warnings)
                : $"Failed to capture window {win.Id} for read_pixels.";
            throw new ComputerUseException(ComputerUseErrorCodes.CaptureFailed, "read_pixels", "none", reason);
        }

        using (raw.Bitmap)
        {
            var frame = BgraFrame.FromBitmap(raw.Bitmap);
            double sx = frame.Width / (double)Math.Max(1, extRect.Width);
            double sy = frame.Height / (double)Math.Max(1, extRect.Height);
            var mapped = new PixelPoint[points.Count];
            for (int i = 0; i < points.Count; i++)
            {
                mapped[i] = new PixelPoint(
                    Math.Clamp((int)Math.Round(points[i].X * sx), 0, frame.Width - 1),
                    Math.Clamp((int)Math.Round(points[i].Y * sy), 0, frame.Height - 1));
            }
            int[] colors = frame.ReadPixelsRgb(mapped);
            return new ReadPixelsResult
            {
                Status = "ok",
                WindowId = win.Id,
                Colors = colors,
                HexColors = colors.Select(PixelDiff.FormatHexRgb).ToArray(),
                Serial = 0,
                Source = raw.Method
            };
        }
    }

    public async Task<WaitForChangeResult> WaitForWindowChangeAsync(
        WindowInfo win,
        SessionState state,
        string afterScreenshotId,
        string? regionPreset = null,
        double? x = null,
        double? y = null,
        double? width = null,
        double? height = null,
        int timeoutMs = 5000,
        bool preferWgc = true,
        string? format = null,
        int quality = 85,
        bool throwOnTimeout = false,
        CancellationToken ct = default,
        int maxWidth = DefaultWindowMaxWidth)
    {
        ct.ThrowIfCancellationRequested();
        string resolvedFormat = NormalizeImageFormat(format);

        if (string.IsNullOrWhiteSpace(afterScreenshotId))
        {
            throw new ComputerUseException(
                ComputerUseErrorCodes.InvalidArgument,
                "wait_for_change",
                "none",
                "after_screenshot_id (or after_id) is required.");
        }

        var baselineShot = state.GetScreenshot(afterScreenshotId);
        if (baselineShot == null || baselineShot.WindowId != win.Id || baselineShot.BaselineFrame == null)
        {
            throw new ComputerUseException(
                ComputerUseErrorCodes.Stale,
                "wait_for_change",
                "none",
                $"Baseline screenshot '{afterScreenshotId}' for window {win.Id} was not found or has expired. Capture a fresh screenshot with computer_get_window_state first.");
        }

        var baseline = baselineShot.BaselineFrame;
        double baseScaleX = (baselineShot.WindowWidth > 0 ? baselineShot.WindowWidth : baseline.Width) / (double)baseline.Width;
        double baseScaleY = (baselineShot.WindowHeight > 0 ? baselineShot.WindowHeight : baseline.Height) / (double)baseline.Height;
        PixelRect? searchRegion = null;
        if (!string.IsNullOrWhiteSpace(regionPreset) || x.HasValue || y.HasValue || width.HasValue || height.HasValue)
        {
            var (rx, ry, rw, rh, _) = ResolveRegionRect(
                baseline.Width, baseline.Height, regionPreset, x, y, width, height, baseScaleX, baseScaleY);
            searchRegion = new PixelRect(rx, ry, rw, rh);
        }

        IntPtr hwnd = new(win.Id);
        var curtain = _windowManager.DetectScreenCurtain(win.Id);
        int clampedTimeout = Math.Clamp(timeoutMs, 0, 60000);
        bool useWgc = preferWgc && _wgc.IsSupported &&
                      !baselineShot.CaptureMethod.StartsWith("print_window", StringComparison.OrdinalIgnoreCase);

        var sw = Stopwatch.StartNew();
        long lastSerial = 0;
        long lastSessionId = 0;
        bool hasCachedWgcLayout = false;
        int cachedWgcFullW = 0;
        int cachedWgcFullH = 0;
        int cachedWgcOffsetX = 0;
        int cachedWgcOffsetY = 0;
        int cachedWgcVisibleW = 0;
        int cachedWgcVisibleH = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsWindow(hwnd))
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.NoWindow,
                    "wait_for_change",
                    "none",
                    $"Window {win.Id} closed while waiting for change.");
            }
            if (IsIconic(hwnd))
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.NotReady,
                    "wait_for_change",
                    "none",
                    $"Window {win.Id} became minimized while waiting for change.");
            }

            if (!GetWindowRect(hwnd, out RECT winRect) || winRect.Width <= 0 || winRect.Height <= 0)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.NotReady,
                    "wait_for_change",
                    "none",
                    $"Window {win.Id} has no visible area.");
            }
            RECT extRect = WindowManager.GetVisibleBounds(hwnd);
            if (extRect.Width <= 0 || extRect.Height <= 0)
                extRect = winRect;

            BgraFrame? currentVisible = null;
            string captureMethod = "wgc";
            RECT originRect = extRect;
            var warnings = new List<string>();
            bool occludedFallback = false;
            bool handledViaPartialReadback = false;

            int remainingMs = clampedTimeout == 0 ? 0 : Math.Max(0, clampedTimeout - (int)sw.ElapsedMilliseconds);

            if (useWgc)
            {
                int waitSlice = clampedTimeout == 0
                    ? 1
                    : (lastSerial == 0
                        ? Math.Min(850, Math.Max(150, remainingMs))
                        : Math.Min(250, Math.Max(15, remainingMs)));
                long effectiveAfter = clampedTimeout == 0 ? 0 : lastSerial;

                // GPU partial-region fast path: once WGC surface layout is known and matches baseline dimensions,
                // read back only the requested searchRegion from the GPU until a real visual diff appears.
                if (searchRegion.HasValue && hasCachedWgcLayout &&
                    cachedWgcVisibleW == baseline.Width && cachedWgcVisibleH == baseline.Height &&
                    cachedWgcOffsetX + searchRegion.Value.X + searchRegion.Value.Width <= cachedWgcFullW &&
                    cachedWgcOffsetY + searchRegion.Value.Y + searchRegion.Value.Height <= cachedWgcFullH)
                {
                    var gpuRegion = new PixelRect(
                        cachedWgcOffsetX + searchRegion.Value.X,
                        cachedWgcOffsetY + searchRegion.Value.Y,
                        searchRegion.Value.Width,
                        searchRegion.Value.Height);

                    var subFrame = await _wgc.TryCaptureWindowBgraAsync(
                        hwnd, region: gpuRegion, afterSerial: effectiveAfter, timeoutMs: waitSlice, ct: ct).ConfigureAwait(false);
                    if (subFrame != null)
                    {
                        if (lastSessionId != 0 && subFrame.Value.SessionId != lastSessionId)
                        {
                            lastSerial = 0;
                            hasCachedWgcLayout = false;
                        }
                        lastSessionId = subFrame.Value.SessionId;
                        lastSerial = subFrame.Value.Serial;

                        if (subFrame.Value.FullWidth == cachedWgcFullW &&
                            subFrame.Value.FullHeight == cachedWgcFullH &&
                            subFrame.Value.Frame.Width == searchRegion.Value.Width &&
                            subFrame.Value.Frame.Height == searchRegion.Value.Height)
                        {
                            handledViaPartialReadback = true;
                            if (PixelDiff.ComputeChangedBoundsAgainstRegion(baseline, subFrame.Value.Frame, searchRegion.Value, out _))
                            {
                                // Change detected in region: pull full cached frame with zero wait to store updated baseline.
                                var fullNow = await _wgc.TryCaptureWindowBgraAsync(
                                    hwnd, region: null, afterSerial: 0, timeoutMs: 250, ct: ct).ConfigureAwait(false);
                                if (fullNow != null)
                                {
                                    lastSessionId = fullNow.Value.SessionId;
                                    lastSerial = fullNow.Value.Serial;
                                    var (cropRect, physOrigin) = ComputeWgcCropAndPhysicalOrigin(
                                        new Size(fullNow.Value.Frame.Width, fullNow.Value.Frame.Height), winRect, extRect);
                                    originRect = physOrigin;
                                    currentVisible = cropRect.HasValue
                                        ? SliceBgraFrame(fullNow.Value.Frame, cropRect.Value)
                                        : fullNow.Value.Frame;
                                    captureMethod = "wgc";
                                }
                            }
                        }
                        else
                        {
                            // Window resized while polling: invalidate layout cache and capture full frame below.
                            hasCachedWgcLayout = false;
                        }
                    }
                }

                if (!handledViaPartialReadback && currentVisible == null)
                {
                    var wgcFrame = await _wgc.TryCaptureWindowBgraAsync(
                        hwnd, region: null, afterSerial: effectiveAfter, timeoutMs: waitSlice, ct: ct).ConfigureAwait(false);
                    if (wgcFrame != null)
                    {
                        if (lastSessionId != 0 && wgcFrame.Value.SessionId != lastSessionId)
                            lastSerial = 0;
                        lastSessionId = wgcFrame.Value.SessionId;
                        lastSerial = wgcFrame.Value.Serial;

                        var (cropRect, physOrigin) = ComputeWgcCropAndPhysicalOrigin(
                            new Size(wgcFrame.Value.Frame.Width, wgcFrame.Value.Frame.Height),
                            winRect,
                            extRect);
                        originRect = physOrigin;
                        currentVisible = cropRect.HasValue
                            ? SliceBgraFrame(wgcFrame.Value.Frame, cropRect.Value)
                            : wgcFrame.Value.Frame;
                        captureMethod = "wgc";

                        hasCachedWgcLayout = true;
                        cachedWgcFullW = wgcFrame.Value.FullWidth;
                        cachedWgcFullH = wgcFrame.Value.FullHeight;
                        cachedWgcOffsetX = cropRect?.X ?? 0;
                        cachedWgcOffsetY = cropRect?.Y ?? 0;
                        cachedWgcVisibleW = currentVisible.Width;
                        cachedWgcVisibleH = currentVisible.Height;
                    }
                }
            }

            if (!handledViaPartialReadback && currentVisible == null && lastSerial == 0)
            {
                var raw = await CaptureRawWindowBitmapAsync(
                    hwnd, preferWgc: false, isOccluded: null, screenCurtainActive: curtain != null,
                    allowOccludedScreenFallback: false, ct: ct).ConfigureAwait(false);
                if (raw.Bitmap != null)
                {
                    using (raw.Bitmap)
                    {
                        currentVisible = BgraFrame.FromBitmap(raw.Bitmap);
                    }
                    captureMethod = raw.Method;
                    originRect = raw.OriginRect;
                    occludedFallback = raw.OccludedFallback;
                    warnings.AddRange(raw.Warnings);
                }
            }

            if (currentVisible != null)
            {
                bool resized = currentVisible.Width != baseline.Width || currentVisible.Height != baseline.Height;
                bool changed;
                PixelRect changedRect;
                if (resized)
                {
                    changed = true;
                    changedRect = new PixelRect(0, 0, currentVisible.Width, currentVisible.Height);
                }
                else
                {
                    changed = PixelDiff.ComputeChangedBounds(baseline, currentVisible, searchRegion, out changedRect);
                }

                if (changed)
                {
                    using var rawCropBmp = currentVisible.ToBitmap(changedRect);
                    Bitmap emitBmp = rawCropBmp;
                    bool ownsEmit = false;
                    try
                    {
                        if (maxWidth > 0 && rawCropBmp.Width > maxWidth)
                        {
                            int newW = maxWidth;
                            int newH = Math.Max(1, (int)Math.Round(rawCropBmp.Height * (newW / (double)rawCropBmp.Width)));
                            emitBmp = ResizeBitmap(rawCropBmp, newW, newH);
                            ownsEmit = true;
                        }

                        double fullScaleX = (originRect.Width > 0 ? originRect.Width : currentVisible.Width) / (double)currentVisible.Width;
                        double fullScaleY = (originRect.Height > 0 ? originRect.Height : currentVisible.Height) / (double)currentVisible.Height;

                        int cropOriginX = originRect.Left + (int)Math.Round(changedRect.X * fullScaleX);
                        int cropOriginY = originRect.Top + (int)Math.Round(changedRect.Y * fullScaleY);
                        int cropPhysW = Math.Max(1, (int)Math.Round(changedRect.Width * fullScaleX));
                        int cropPhysH = Math.Max(1, (int)Math.Round(changedRect.Height * fullScaleY));

                        var (info, cached) = SaveAndRegister(
                            emitBmp,
                            state,
                            win.Id,
                            cropOriginX,
                            cropOriginY,
                            cropPhysW,
                            cropPhysH,
                            extRect.Width,
                            extRect.Height,
                            zIndex: 0,
                            captureMethod: resized ? $"{captureMethod}_resized" : $"{captureMethod}_diff",
                            isPopup: false,
                            resolvedOutputPath: null,
                            resolvedFormat: resolvedFormat,
                            quality: quality,
                            preserveLosslessForOcr: false,
                            precomputedLosslessPngBytes: null,
                            occludedFallback: occludedFallback,
                            screenCurtainActive: curtain != null,
                            warnings: warnings,
                            windowOriginX: extRect.Left,
                            windowOriginY: extRect.Top,
                            baselineFrame: currentVisible);

                        state.RegisterScreenshot(cached);

                        return new WaitForChangeResult
                        {
                            Status = "ok",
                            Changed = true,
                            Resized = resized,
                            ElapsedMs = sw.ElapsedMilliseconds,
                            Window = _windowManager.GetWindow(win.Id),
                            ChangedRegion = new ElementBoundsDto
                            {
                                X = changedRect.X,
                                Y = changedRect.Y,
                                Width = changedRect.Width,
                                Height = changedRect.Height
                            },
                            Screenshot = info,
                            ScreenCurtain = curtain,
                            Warnings = warnings.Count > 0 ? warnings : null
                        };
                    }
                    finally
                    {
                        if (ownsEmit) emitBmp.Dispose();
                    }
                }
            }

            if (clampedTimeout == 0 || sw.ElapsedMilliseconds >= clampedTimeout)
            {
                if (throwOnTimeout)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.Timeout,
                        "wait_for_change",
                        "none",
                        $"No visual change detected in window {win.Id} within {clampedTimeout}ms.");
                }

                return new WaitForChangeResult
                {
                    Status = "timeout",
                    Changed = false,
                    Resized = false,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    Window = win,
                    ScreenCurtain = curtain
                };
            }

            // If WGC wasn't used (PrintWindow fallback), pace polling cleanly.
            if (!useWgc || lastSerial == 0)
            {
                int delayMs = Math.Min(60, Math.Max(10, clampedTimeout - (int)sw.ElapsedMilliseconds));
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }
    }

    private (ScreenshotInfo Info, CachedScreenshot Cached) SaveAndRegister(
        Bitmap bmp,
        SessionState state,
        long windowId,
        int originX,
        int originY,
        int physW,
        int physH,
        int windowW,
        int windowH,
        int zIndex,
        string captureMethod,
        bool isPopup,
        string? resolvedOutputPath,
        string resolvedFormat,
        int quality,
        bool preserveLosslessForOcr,
        byte[]? precomputedLosslessPngBytes,
        bool occludedFallback,
        bool screenCurtainActive,
        List<string>? warnings,
        int? windowOriginX = null,
        int? windowOriginY = null,
        BgraFrame? baselineFrame = null,
        bool persistToDisk = true)
    {
        double scaleX = physW / (double)bmp.Width;
        double scaleY = physH / (double)bmp.Height;

        var (encodedBytes, mimeType, ext) = EncodeBitmap(bmp, resolvedFormat, quality);
        byte[]? losslessPngBytes = precomputedLosslessPngBytes;
        if (preserveLosslessForOcr && losslessPngBytes == null)
        {
            if (mimeType == "image/png")
            {
                losslessPngBytes = encodedBytes;
            }
            else
            {
                (losslessPngBytes, _, _) = EncodeBitmap(bmp, "png", 100);
            }
        }

        string ssId = state.NextScreenshotId();
        bool isTempFile = string.IsNullOrWhiteSpace(resolvedOutputPath);
        string savePath = isTempFile
            ? Path.Combine(TempDir, $"{ssId}{ext}")
            : resolvedOutputPath!;
        bool shouldWriteDisk = !isTempFile || persistToDisk;

        if (shouldWriteDisk)
        {
            string? dir = Path.GetDirectoryName(savePath);
            if (!isTempFile)
            {
                // Re-validate immediately before directory creation and write to narrow TOCTOU window.
                if (IsForbiddenReparsePoint(savePath))
                    throw new InvalidOperationException("output_path became a symlink, junction, or forbidden reparse point before write.");
                string? checkDir = dir;
                while (!string.IsNullOrEmpty(checkDir))
                {
                    if (IsForbiddenReparsePoint(checkDir))
                        throw new InvalidOperationException($"output_path ancestor '{checkDir}' became a forbidden reparse point before write.");
                    string? parent = Path.GetDirectoryName(checkDir);
                    if (string.Equals(parent, checkDir, StringComparison.OrdinalIgnoreCase))
                        break;
                    checkDir = parent;
                }
            }
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (!isTempFile && IsForbiddenReparsePoint(savePath))
                throw new InvalidOperationException("output_path became a symlink, junction, or forbidden reparse point before write.");

            File.WriteAllBytes(savePath, encodedBytes);

            if (isTempFile && Interlocked.Increment(ref _saveCounter) % 10 == 0)
            {
                PruneTempFiles(TempDir, DefaultMaxRetainedTempFiles);
            }
        }

        var cached = new CachedScreenshot
        {
            Id = ssId,
            WindowId = windowId,
            FilePath = shouldWriteDisk ? savePath : null,
            PendingFilePath = shouldWriteDisk ? null : savePath,
            EncodedBytes = shouldWriteDisk ? null : encodedBytes,
            MimeType = mimeType,
            OriginX = originX,
            OriginY = originY,
            WindowOriginX = windowOriginX,
            WindowOriginY = windowOriginY,
            PhysicalWidth = physW,
            PhysicalHeight = physH,
            WindowWidth = windowW > 0 ? windowW : physW,
            WindowHeight = windowH > 0 ? windowH : physH,
            ImageWidth = bmp.Width,
            ImageHeight = bmp.Height,
            ScaleX = scaleX,
            ScaleY = scaleY,
            CapturedAtUtc = DateTime.UtcNow,
            CaptureMethod = captureMethod,
            BaselineFrame = baselineFrame
        };

        var info = new ScreenshotInfo
        {
            Id = ssId,
            WindowId = windowId,
            Path = shouldWriteDisk ? savePath.Replace('\\', '/') : "",
            Width = bmp.Width,
            Height = bmp.Height,
            PhysicalWidth = physW,
            PhysicalHeight = physH,
            OriginX = originX,
            OriginY = originY,
            ScaleX = Math.Round(scaleX, 4),
            ScaleY = Math.Round(scaleY, 4),
            ZIndex = zIndex,
            CaptureMethod = captureMethod,
            IsPopup = isPopup,
            Format = resolvedFormat,
            Warnings = warnings != null && warnings.Count > 0 ? new List<string>(warnings) : null,
            OccludedFallback = occludedFallback,
            ScreenCurtainActive = screenCurtainActive,
            ImageBytes = encodedBytes,
            LosslessPngBytes = losslessPngBytes,
            MimeType = mimeType
        };

        return (info, cached);
    }

    private static Bitmap ResizeBitmap(Bitmap src, int newW, int newH)
    {
        var resized = new Bitmap(newW, newH, PixelFormat.Format32bppArgb);
        try
        {
            using var g = Graphics.FromImage(resized);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(src, 0, 0, newW, newH);
            return resized;
        }
        catch
        {
            resized.Dispose();
            throw;
        }
    }

    private static OcrEngine? SelectOcrEngine(
        string? requestedLanguage,
        out List<string> availableLanguages,
        out string? warning)
    {
        warning = null;
        var langs = OcrEngine.AvailableRecognizerLanguages;
        availableLanguages = langs.Select(l => l.LanguageTag).ToList();

        if (langs.Count == 0)
        {
            warning = "No Windows OCR language packs are installed. Install a Windows language pack (e.g., Korean 'ko-KR' or English 'en-US') to enable OCR.";
            return null;
        }

        if (!string.IsNullOrWhiteSpace(requestedLanguage))
        {
            string req = requestedLanguage.Trim();
            var exact = langs.FirstOrDefault(l => l.LanguageTag.Equals(req, StringComparison.OrdinalIgnoreCase));
            var prefix = exact ?? langs.FirstOrDefault(l =>
                l.LanguageTag.StartsWith(req + "-", StringComparison.OrdinalIgnoreCase) ||
                req.StartsWith(l.LanguageTag + "-", StringComparison.OrdinalIgnoreCase));

            if (prefix != null)
            {
                var explicitEngine = OcrEngine.TryCreateFromLanguage(prefix);
                if (explicitEngine != null)
                    return explicitEngine;
            }

            warning = $"Requested OCR language '{requestedLanguage}' is not installed (available: {string.Join(", ", availableLanguages)}). Falling back to available Windows OCR language.";
        }

        // Prefer Korean ('ko' / 'ko-KR') when installed because Windows Korean OCR reads both Hangul and Latin/English text,
        // whereas English OCR silently drops Korean characters on English-primary Windows systems.
        var korean = langs.FirstOrDefault(l => l.LanguageTag.Equals("ko-KR", StringComparison.OrdinalIgnoreCase))
            ?? langs.FirstOrDefault(l => l.LanguageTag.Equals("ko", StringComparison.OrdinalIgnoreCase) ||
                                         l.LanguageTag.StartsWith("ko-", StringComparison.OrdinalIgnoreCase));
        if (korean != null)
        {
            var koEngine = OcrEngine.TryCreateFromLanguage(korean);
            if (koEngine != null)
                return koEngine;
        }

        var fallbackEngine = OcrEngine.TryCreateFromUserProfileLanguages()
            ?? OcrEngine.TryCreateFromLanguage(langs[0]);

        if (fallbackEngine == null)
        {
            warning = $"Windows OCR engine could not be initialized (available packs: {string.Join(", ", availableLanguages)}).";
            return null;
        }

        if (korean == null && string.IsNullOrWhiteSpace(requestedLanguage))
        {
            warning ??= $"Korean Windows OCR language pack ('ko-KR') is not installed (available: {string.Join(", ", availableLanguages)}). Using '{fallbackEngine.RecognizerLanguage?.LanguageTag}'; Korean text will not be recognized until the Korean OCR pack is installed.";
        }

        return fallbackEngine;
    }

    public (bool Available, string? Language) ProbeWindowsOcr()
    {
        var detailed = ProbeWindowsOcrDetailed();
        return (detailed.Available, detailed.DefaultLanguage);
    }

    public (bool Available, string? DefaultLanguage, List<string> AvailableLanguages, bool KoreanAvailable, string? Warning)
        ProbeWindowsOcrDetailed(string? requestedLanguage = null)
    {
        try
        {
            var engine = SelectOcrEngine(requestedLanguage, out var availableLangs, out var warning);
            bool hasKorean = availableLangs.Any(l =>
                l.Equals("ko", StringComparison.OrdinalIgnoreCase) ||
                l.StartsWith("ko-", StringComparison.OrdinalIgnoreCase));
            if (engine == null)
            {
                return (false, null, availableLangs, hasKorean, warning);
            }
            return (true, engine.RecognizerLanguage?.LanguageTag, availableLangs, hasKorean, warning);
        }
        catch (Exception ex)
        {
            return (false, null, new List<string>(), false, $"Windows OCR probe failed: {ex.Message}");
        }
    }

    public async Task<OcrRunResult> RunWindowsOcrDetailedAsync(
        byte[] imageBytes,
        string? ocrLanguage = null,
        string? screenshotId = null,
        CancellationToken ct = default)
    {
        var result = new OcrRunResult();
        if (imageBytes == null || imageBytes.Length == 0)
        {
            result.Warning = "OCR skipped: empty image buffer.";
            LastOcrWarning = result.Warning;
            return result;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var engine = SelectOcrEngine(ocrLanguage, out var availableLangs, out var langWarning);
            result.AvailableLanguages = availableLangs;
            result.Warning = langWarning;

            if (engine == null)
            {
                result.Succeeded = false;
                LastOcrLanguage = null;
                LastOcrWarning = result.Warning;
                return result;
            }

            result.Language = engine.RecognizerLanguage?.LanguageTag;
            LastOcrLanguage = result.Language;

            using var ms = new MemoryStream(imageBytes);
            using var ras = ms.AsRandomAccessStream();

            var decoder = await BitmapDecoder.CreateAsync(ras).AsTask(ct).ConfigureAwait(false);
            uint pxW = decoder.PixelWidth;
            uint pxH = decoder.PixelHeight;
            if (pxW == 0 || pxH == 0)
            {
                result.Succeeded = false;
                result.Warning = "OCR failed: decoded image has zero dimensions.";
                LastOcrWarning = result.Warning;
                return result;
            }

            uint maxDim = OcrEngine.MaxImageDimension;
            if (maxDim == 0) maxDim = 10000;

            double ocrScale = 1.0;
            SoftwareBitmap softBmp;
            if (pxW > maxDim || pxH > maxDim)
            {
                ocrScale = Math.Min((double)maxDim / pxW, (double)maxDim / pxH);
                uint scaledW = Math.Max(1u, (uint)Math.Floor(pxW * ocrScale));
                uint scaledH = Math.Max(1u, (uint)Math.Floor(pxH * ocrScale));
                var transform = new BitmapTransform
                {
                    ScaledWidth = scaledW,
                    ScaledHeight = scaledH,
                    InterpolationMode = BitmapInterpolationMode.Fant
                };
                softBmp = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);

                string scaleNote = $"Image ({pxW}x{pxH}) exceeded OcrEngine.MaxImageDimension ({maxDim}) and was scaled proportionally to {scaledW}x{scaledH} for OCR.";
                result.Warning = string.IsNullOrWhiteSpace(result.Warning) ? scaleNote : $"{result.Warning} {scaleNote}";
            }
            else
            {
                softBmp = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied).AsTask(ct).ConfigureAwait(false);
            }

            using (softBmp)
            {
                var ocrResult = await engine.RecognizeAsync(softBmp).AsTask(ct).ConfigureAwait(false);
                double invScale = ocrScale > 0 ? 1.0 / ocrScale : 1.0;

                foreach (var line in ocrResult.Lines)
                {
                    if (string.IsNullOrWhiteSpace(line.Text) || line.Words.Count == 0) continue;
                    double minX = line.Words.Min(w => w.BoundingRect.X) * invScale;
                    double minY = line.Words.Min(w => w.BoundingRect.Y) * invScale;
                    double maxX = line.Words.Max(w => w.BoundingRect.X + w.BoundingRect.Width) * invScale;
                    double maxY = line.Words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height) * invScale;

                    result.Lines.Add(new OcrLineInfo
                    {
                        Text = line.Text.Trim(),
                        X = (int)Math.Round(minX),
                        Y = (int)Math.Round(minY),
                        Width = (int)Math.Round(maxX - minX),
                        Height = (int)Math.Round(maxY - minY),
                        CoordinateSpace = "image_pixels",
                        ScreenshotId = screenshotId
                    });
                }
            }

            result.Succeeded = true;
            LastOcrWarning = result.Warning;
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Succeeded = false;
            string errMsg = $"Windows OCR failed: {ex.Message}";
            result.Warning = string.IsNullOrWhiteSpace(result.Warning) ? errMsg : $"{result.Warning} {errMsg}";
            LastOcrWarning = result.Warning;
            return result;
        }
    }

    public async Task<List<OcrLineInfo>> RunWindowsOcrAsync(
        byte[] pngBytes,
        string? ocrLanguage = null,
        string? screenshotId = null,
        CancellationToken ct = default)
    {
        var res = await RunWindowsOcrDetailedAsync(pngBytes, ocrLanguage, screenshotId, ct).ConfigureAwait(false);
        return res.Lines;
    }

    internal static unsafe BlankAnalysis AnalyzeRawBgraBuffer(IntPtr scan0, int width, int height, int stride)
    {
        if (scan0 == IntPtr.Zero || width <= 0 || height <= 0)
            return new BlankAnalysis(true, true, true);

        bool allTransparent = true;
        bool allBlack = true;
        bool uniform = true;
        uint? firstArgb = null;

        // Primary pass: 64x64 grid (fast early-exit on normal UI, much denser than 16x16).
        int stepX = Math.Max(1, width / 64);
        int stepY = Math.Max(1, height / 64);

        byte* basePtr = (byte*)scan0;
        for (int y = stepY / 2; y < height; y += stepY)
        {
            // Works unconditionally for BOTH top-down (stride > 0) and bottom-up (stride < 0) bitmaps:
            // Scan0 points to row 0, and row y is always at Scan0 + y * stride.
            byte* row = basePtr + (long)y * stride;
            for (int x = stepX / 2; x < width; x += stepX)
            {
                int off = x * 4;
                byte b = row[off];
                byte g = row[off + 1];
                byte r = row[off + 2];
                byte a = row[off + 3];

                if (a != 0) allTransparent = false;
                if ((r | g | b) != 0) allBlack = false;

                uint argb = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
                if (firstArgb == null) firstArgb = argb;
                else if (argb != firstArgb.Value) uniform = false;

                if (!allTransparent && !allBlack && !uniform)
                    return new BlankAnalysis(false, false, false);
            }
        }

        // Secondary fine pass only when the primary pass saw blank/dark/uniform pixels,
        // so thin high-contrast text on dark blind-user themes is never misclassified as blank.
        if (allTransparent || allBlack || uniform)
        {
            int fineStepX = Math.Max(1, width / 256);
            int fineStepY = Math.Max(1, height / 256);
            for (int y = 0; y < height; y += fineStepY)
            {
                byte* row = basePtr + (long)y * stride;
                for (int x = 0; x < width; x += fineStepX)
                {
                    int off = x * 4;
                    byte b = row[off];
                    byte g = row[off + 1];
                    byte r = row[off + 2];
                    byte a = row[off + 3];

                    if (a != 0) allTransparent = false;
                    if ((r | g | b) != 0) allBlack = false;

                    uint argb = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
                    if (firstArgb == null) firstArgb = argb;
                    else if (argb != firstArgb.Value) uniform = false;

                    if (!allTransparent && !allBlack && !uniform)
                        return new BlankAnalysis(false, false, false);
                }
            }
        }

        return new BlankAnalysis(allTransparent, allBlack, uniform);
    }

    internal static BgraFrame CropBgraFrame(BgraFrame src, Rectangle rect)
    {
        int x = Math.Clamp(rect.X, 0, Math.Max(0, src.Width - 1));
        int y = Math.Clamp(rect.Y, 0, Math.Max(0, src.Height - 1));
        int w = Math.Clamp(rect.Width, 1, src.Width - x);
        int h = Math.Clamp(rect.Height, 1, src.Height - y);

        if (x == 0 && y == 0 && w == src.Width && h == src.Height)
            return src;

        int dstStride = checked(w * 4);
        byte[] dstPixels = new byte[checked(dstStride * h)];
        for (int row = 0; row < h; row++)
        {
            System.Buffer.BlockCopy(src.Pixels, (y + row) * src.Stride + x * 4, dstPixels, row * dstStride, dstStride);
        }
        return new BgraFrame(w, h, dstPixels, dstStride);
    }

    internal static BlankAnalysis AnalyzeBgraFrameBlank(BgraFrame frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0)
            return new BlankAnalysis(true, true, true);

        var handle = GCHandle.Alloc(frame.Pixels, GCHandleType.Pinned);
        try
        {
            return AnalyzeRawBgraBuffer(handle.AddrOfPinnedObject(), frame.Width, frame.Height, frame.Stride);
        }
        finally
        {
            handle.Free();
        }
    }

    internal static BlankAnalysis AnalyzeBitmapBlank(Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        if (w <= 0 || h <= 0)
            return new BlankAnalysis(true, true, true);

        var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            return AnalyzeRawBgraBuffer(bd.Scan0, w, h, bd.Stride);
        }
        finally
        {
            bmp.UnlockBits(bd);
        }
    }

    private static void DrawSetOfMarks(
        Bitmap bmp,
        IReadOnlyList<CachedElement> elements,
        int originX,
        int originY,
        double scaleX,
        double scaleY)
    {
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
        using var borderPen = new Pen(Color.FromArgb(190, 239, 68, 68), 1.5f);
        using var bgBrush = new SolidBrush(Color.FromArgb(215, 220, 38, 38));
        using var textBrush = new SolidBrush(Color.White);

        foreach (var el in elements)
        {
            if (el.Actions.Count == 0 && !el.HasFocus) continue;
            if (el.ScreenWidth <= 2 || el.ScreenHeight <= 2) continue;

            float rx = (float)((el.ScreenX - originX) / scaleX);
            float ry = (float)((el.ScreenY - originY) / scaleY);
            float rw = (float)(el.ScreenWidth / scaleX);
            float rh = (float)(el.ScreenHeight / scaleY);

            if (rx + rw < 0 || ry + rh < 0 || rx > bmp.Width || ry > bmp.Height) continue;

            g.DrawRectangle(borderPen, rx, ry, rw, rh);

            string label = el.Index.ToString();
            var sz = g.MeasureString(label, font);
            float bx = Math.Clamp(rx, 0, Math.Max(0, bmp.Width - sz.Width - 4));
            float by = Math.Clamp(ry - sz.Height + 2, 0, Math.Max(0, bmp.Height - sz.Height));
            g.FillRectangle(bgBrush, bx, by, sz.Width + 2, sz.Height - 1);
            g.DrawString(label, font, textBrush, bx + 1, by);
        }
    }

    private static void DrawOptionalOverlay(
        Bitmap bmp,
        int originX,
        int originY,
        double scaleX,
        double scaleY,
        bool drawGrid,
        bool drawCursor)
    {
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        if (drawGrid)
        {
            using var minorPen = new Pen(Color.FromArgb(70, 0, 200, 255), 1);
            using var majorPen = new Pen(Color.FromArgb(110, 255, 60, 60), 1);
            using var bgBrush = new SolidBrush(Color.FromArgb(170, 0, 0, 0));
            using var txtBrush = new SolidBrush(Color.Yellow);
            using var font = new Font("Consolas", 8f, FontStyle.Bold);

            for (int x = 100; x < bmp.Width; x += 100)
            {
                g.DrawLine(x % 500 == 0 ? majorPen : minorPen, x, 0, x, bmp.Height);
                g.FillRectangle(bgBrush, x + 2, 2, 34, 14);
                g.DrawString(x.ToString(), font, txtBrush, x + 3, 2);
            }
            for (int y = 100; y < bmp.Height; y += 100)
            {
                g.DrawLine(y % 500 == 0 ? majorPen : minorPen, 0, y, bmp.Width, y);
                g.FillRectangle(bgBrush, 2, y + 2, 34, 14);
                g.DrawString(y.ToString(), font, txtBrush, 3, y + 2);
            }
        }

        if (drawCursor && GetCursorPos(out POINT pt))
        {
            float cx = (float)((pt.X - originX) / scaleX);
            float cy = (float)((pt.Y - originY) / scaleY);
            if (cx >= 0 && cy >= 0 && cx < bmp.Width && cy < bmp.Height)
            {
                using var pen = new Pen(Color.FromArgb(220, 255, 40, 40), 2f);
                g.DrawEllipse(pen, cx - 8, cy - 8, 16, 16);
                g.DrawLine(pen, cx - 13, cy, cx + 13, cy);
                g.DrawLine(pen, cx, cy - 13, cx, cy + 13);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _wgc.Dispose();
        if (Interlocked.Decrement(ref _liveInstances) <= 0)
        {
            CleanupTempDir();
        }
    }
}
