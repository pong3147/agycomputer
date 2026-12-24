<#
.SYNOPSIS
  Builds and installs the Antigravity Computer Use v3 plugin on Windows.
.DESCRIPTION
  Compiles src/ComputerUseServer.csproj (.NET 10 Windows) in an isolated temporary
  staging directory, installs the plugin bundle into ~/.gemini/config/plugins/computer-use
  (or a custom -TargetDir), preserves existing mcp_config.json custom env settings,
  and runs a diagnostic self-test.
.PARAMETER TargetDir
  Destination directory for the installed plugin bundle. Defaults to
  "$env:USERPROFILE\.gemini\config\plugins\computer-use". Must not be the
  repository root, a subdirectory of it, or a parent directory of it.
.PARAMETER StopRunning
  Optional switch to stop running ComputerUseServer.exe or legacy server.py
  processes belonging to TargetDir before swapping binaries.
#>
[CmdletBinding()]
param(
    [string]$TargetDir = (Join-Path $env:USERPROFILE ".gemini\config\plugins\computer-use"),
    [switch]$StopRunning
)

$ErrorActionPreference = "Stop"

function Normalize-CanonicalPath {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )
    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw "Path cannot be empty."
    }
    $resolved = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    $full = [System.IO.Path]::GetFullPath($resolved)
    $root = [System.IO.Path]::GetPathRoot($full)
    if ($full.Length -gt $root.Length) {
        return $full.TrimEnd('\', '/')
    }
    return $full
}

function Assert-SafeTargetDir {
    param(
        [Parameter(Mandatory = $true)]
        [string]$CanonicalTarget,
        [Parameter(Mandatory = $true)]
        [string]$CanonicalRepo
    )
    $targetCmp = $CanonicalTarget.TrimEnd('\', '/')
    $repoCmp = $CanonicalRepo.TrimEnd('\', '/')
    $targetRootCmp = ([System.IO.Path]::GetPathRoot($CanonicalTarget)).TrimEnd('\', '/')

    if ($targetCmp -ieq $targetRootCmp) {
        throw "Refusing to install directly into drive root '$CanonicalTarget'. Pass a dedicated plugin directory via -TargetDir."
    }
    if ($targetCmp -ieq $repoCmp) {
        throw "Refusing in-place install: -TargetDir ('$CanonicalTarget') is the same directory as the repository root ('$CanonicalRepo'). Choose a separate plugin directory (e.g. default ~/.gemini/config/plugins/computer-use)."
    }
    if ($targetCmp.StartsWith($repoCmp + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to install inside the repository: -TargetDir ('$CanonicalTarget') is a subdirectory of repository root ('$CanonicalRepo'). Choose a separate plugin directory."
    }
    if ($repoCmp.StartsWith($targetCmp + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to install into a parent directory of the repository: -TargetDir ('$CanonicalTarget') contains repository root ('$CanonicalRepo') and could clobber repository files."
    }
}

function Resolve-DotNet10 {
    $candidates = New-Object System.Collections.Generic.List[string]
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

    $addCandidate = {
        param([string]$p)
        if (-not [string]::IsNullOrWhiteSpace($p) -and (Test-Path -LiteralPath $p)) {
            $norm = [System.IO.Path]::GetFullPath($p)
            if ($seen.Add($norm)) {
                $candidates.Add($norm)
            }
        }
    }

    # Prefer system Program Files dotnet first, then PATH, then user ~/.dotnet
    if ($env:ProgramFiles) {
        & $addCandidate (Join-Path $env:ProgramFiles "dotnet\dotnet.exe")
    }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd -and $cmd.Source) {
        & $addCandidate $cmd.Source
    }
    if ($env:USERPROFILE) {
        & $addCandidate (Join-Path $env:USERPROFILE ".dotnet\dotnet.exe")
    }

    foreach ($exe in $candidates) {
        $prevEap = $ErrorActionPreference
        try {
            $ErrorActionPreference = "Continue"
            $sdks = & $exe --list-sdks 2>$null
            $exitCode = $LASTEXITCODE
        } catch {
            $sdks = $null
            $exitCode = 1
        } finally {
            $ErrorActionPreference = $prevEap
        }

        if ($exitCode -eq 0 -and $sdks -and (($sdks -join "`n") -match '(?m)^10\.')) {
            return $exe
        }
    }

    throw ".NET 10 SDK (net10.0-windows) was not found in Program Files, PATH, or $env:USERPROFILE\.dotnet. Install .NET 10 SDK first (https://dotnet.microsoft.com/download/dotnet/10.0)."
}

function Test-NodePrerequisite {
    $nodeCmd = Get-Command node -ErrorAction SilentlyContinue
    if (-not $nodeCmd -or -not $nodeCmd.Source) {
        Write-Warning "Node.js not found on PATH. Native MCP tools will work, but computer_js REPL requires Node.js 20+."
        return
    }

    $prevEap = $ErrorActionPreference
    try {
        $ErrorActionPreference = "Continue"
        $nodeVerRaw = (& $nodeCmd.Source --version 2>$null)
        $nodeExit = $LASTEXITCODE
    } catch {
        $nodeVerRaw = $null
        $nodeExit = 1
    } finally {
        $ErrorActionPreference = $prevEap
    }

    $nodeVer = if ($nodeVerRaw) { ($nodeVerRaw | Out-String).Trim() } else { "" }
    if ($nodeExit -ne 0 -or -not ($nodeVer -match '^v?(\d+)\.')) {
        Write-Warning "Could not determine Node.js version from '$($nodeCmd.Source)'. computer_js REPL requires Node.js 20+."
        return
    }

    $major = [int]$Matches[1]
    if ($major -lt 20) {
        Write-Warning "Node.js $nodeVer detected, but computer_js REPL requires Node.js 20+. Please upgrade Node.js."
    } else {
        Write-Host "==> Using Node.js: $nodeVer ($($nodeCmd.Source))" -ForegroundColor DarkCyan
    }
}

function Find-RunningServerProcesses {
    param(
        [Parameter(Mandatory = $true)]
        [string]$CanonicalTarget
    )
    $found = New-Object System.Collections.Generic.List[object]
    $targetPrefix = $CanonicalTarget.TrimEnd('\', '/') + '\'
    $targetExe = Join-Path (Join-Path $CanonicalTarget "bin") "ComputerUseServer.exe"
    $targetServerPy = Join-Path $CanonicalTarget "server.py"

    # Check running ComputerUseServer.exe processes
    $csProcs = Get-Process -Name "ComputerUseServer" -ErrorAction SilentlyContinue
    foreach ($p in $csProcs) {
        $exePath = $null
        try { $exePath = $p.MainModule.FileName } catch { }
        $isTarget = $false
        if ($exePath) {
            try {
                $normExe = [System.IO.Path]::GetFullPath($exePath)
                $isTarget = ($normExe -ieq $targetExe) -or $normExe.StartsWith($targetPrefix, [System.StringComparison]::OrdinalIgnoreCase)
            } catch { }
        }
        $found.Add([pscustomobject]@{
            Id       = $p.Id
            Name     = $p.ProcessName
            Path     = $exePath
            IsTarget = $isTarget
        })
    }

    # Check legacy python server.py processes
    try {
        $pyProcs = Get-CimInstance -ClassName Win32_Process -Filter "Name='python.exe' OR Name='pythonw.exe' OR Name='py.exe'" -ErrorAction SilentlyContinue
        foreach ($p in $pyProcs) {
            $cmdLine = [string]$p.CommandLine
            if (-not [string]::IsNullOrWhiteSpace($cmdLine) -and $cmdLine -match '(?i)server\.py\b') {
                $isTarget = ($cmdLine.IndexOf($CanonicalTarget, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) -or
                            ($cmdLine.IndexOf($targetServerPy, [System.StringComparison]::OrdinalIgnoreCase) -ge 0)
                if ($isTarget) {
                    $found.Add([pscustomobject]@{
                        Id       = [int]$p.ProcessId
                        Name     = [string]$p.Name
                        Path     = $cmdLine
                        IsTarget = $true
                    })
                }
            }
        }
    } catch { }

    return $found
}

function ConvertTo-OrderedHashtable {
    param($InputObject)
    $result = [ordered]@{}
    if ($null -eq $InputObject) {
        return $result
    }
    if ($InputObject -is [System.Collections.IDictionary]) {
        foreach ($key in $InputObject.Keys) {
            $result[[string]$key] = $InputObject[$key]
        }
        return $result
    }
    if ($InputObject -is [psobject]) {
        foreach ($prop in $InputObject.PSObject.Properties) {
            if ($prop.MemberType -in @("NoteProperty", "Property")) {
                $result[$prop.Name] = $prop.Value
            }
        }
    }
    return $result
}

function Swap-StagedBinaries {
    param(
        [Parameter(Mandatory = $true)]
        [string]$StagingBinDir,
        [Parameter(Mandatory = $true)]
        [string]$CanonicalTarget
    )
    $binDir = [System.IO.Path]::GetFullPath((Join-Path $CanonicalTarget "bin"))
    $binDirPrefix = $binDir.TrimEnd('\', '/') + '\'
    $backupDir = [System.IO.Path]::GetFullPath((Join-Path $CanonicalTarget (".bin_old_" + [DateTime]::UtcNow.ToString("yyyyMMddHHmmss") + "_" + [Guid]::NewGuid().ToString("N").Substring(0, 6))))
    $movedPairs = New-Object System.Collections.Generic.List[object]
    $movedLocked = $false

    $restoreMovedBinaries = {
        for ($i = $movedPairs.Count - 1; $i -ge 0; $i--) {
            $pair = $movedPairs[$i]
            try {
                $srcParent = Split-Path -Parent $pair.Src
                if (-not (Test-Path -LiteralPath $srcParent)) {
                    New-Item -ItemType Directory -Path $srcParent -Force | Out-Null
                }
                if (Test-Path -LiteralPath $pair.Dst) {
                    Move-Item -LiteralPath $pair.Dst -Destination $pair.Src -Force -ErrorAction SilentlyContinue
                }
            } catch { }
        }
    }

    if (Test-Path -LiteralPath $binDir) {
        $existingFiles = @(Get-ChildItem -LiteralPath $binDir -Recurse -File -ErrorAction Stop)
        if ($existingFiles.Count -gt 0) {
            New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
            try {
                foreach ($f in $existingFiles) {
                    $fullSrc = [System.IO.Path]::GetFullPath($f.FullName)
                    if (-not $fullSrc.StartsWith($binDirPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                        throw "Unexpected file outside target bin directory: $fullSrc"
                    }
                    $rel = $fullSrc.Substring($binDirPrefix.Length)
                    $destPath = [System.IO.Path]::GetFullPath((Join-Path $backupDir $rel))
                    $destParent = Split-Path -Parent $destPath
                    if (-not (Test-Path -LiteralPath $destParent)) {
                        New-Item -ItemType Directory -Path $destParent -Force | Out-Null
                    }
                    Move-Item -LiteralPath $fullSrc -Destination $destPath -Force -ErrorAction Stop
                    $movedPairs.Add([pscustomobject]@{ Src = $fullSrc; Dst = $destPath })
                }
            } catch {
                $moveErr = $_.Exception.Message
                # Roll back moved files so TargetDir\bin remains completely intact on non-movable lock
                & $restoreMovedBinaries
                Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
                throw "Cannot replace locked file in '$binDir' ($moveErr). Close Antigravity (or re-run with -StopRunning), then re-run install.ps1."
            }

            # Remove empty subdirectories left in binDir before copying staged files
            Get-ChildItem -LiteralPath $binDir -Recurse -Directory -ErrorAction SilentlyContinue |
                Sort-Object { $_.FullName.Length } -Descending |
                ForEach-Object {
                    if (@(Get-ChildItem -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue).Count -eq 0) {
                        Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue
                    }
                }
        }
    } else {
        New-Item -ItemType Directory -Path $binDir -Force | Out-Null
    }

    # Copy staged build output into canonical binDir (roll back cleanly if any copy fails)
    $stagedPrefix = ([System.IO.Path]::GetFullPath($StagingBinDir)).TrimEnd('\', '/') + '\'
    $stagedFiles = @(Get-ChildItem -LiteralPath $StagingBinDir -Recurse -File -ErrorAction Stop)
    $copiedFiles = New-Object System.Collections.Generic.List[string]
    try {
        foreach ($sf in $stagedFiles) {
            $fullStaged = [System.IO.Path]::GetFullPath($sf.FullName)
            $rel = $fullStaged.Substring($stagedPrefix.Length)
            $targetFile = [System.IO.Path]::GetFullPath((Join-Path $binDir $rel))
            $targetParent = Split-Path -Parent $targetFile
            if (-not (Test-Path -LiteralPath $targetParent)) {
                New-Item -ItemType Directory -Path $targetParent -Force | Out-Null
            }
            Copy-Item -LiteralPath $fullStaged -Destination $targetFile -Force -ErrorAction Stop
            $copiedFiles.Add($targetFile)
        }
    } catch {
        $copyErr = $_.Exception.Message
        for ($i = $copiedFiles.Count - 1; $i -ge 0; $i--) {
            try {
                if (Test-Path -LiteralPath $copiedFiles[$i]) {
                    Remove-Item -LiteralPath $copiedFiles[$i] -Force -ErrorAction SilentlyContinue
                }
            } catch { }
        }
        & $restoreMovedBinaries
        if (Test-Path -LiteralPath $backupDir) {
            $remainingBackup = @(Get-ChildItem -LiteralPath $backupDir -Recurse -File -ErrorAction SilentlyContinue)
            if ($remainingBackup.Count -eq 0) {
                Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
        $backupNote = if (Test-Path -LiteralPath $backupDir) { " Any un-restored backup files remain at '$backupDir'." } else { "" }
        throw "Failed while copying staged binaries into '$binDir' ($copyErr). Attempted rollback of previous binaries.$backupNote"
    }

    # Clean up backup directory; if locked handles remain, keep it as .bin_old_* and report live swap
    $retainedBackupDir = $null
    if (Test-Path -LiteralPath $backupDir) {
        Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $backupDir) {
            $movedLocked = $true
            $retainedBackupDir = $backupDir
        }
    }

    return [pscustomobject]@{
        MovedLocked = $movedLocked
        BackupDir   = $retainedBackupDir
    }
}

# 1. Canonicalize paths relative to $PWD BEFORE any file operations or Set-Location
$RepoRoot = Normalize-CanonicalPath (Split-Path -Parent $MyInvocation.MyCommand.Path)
$TargetDir = Normalize-CanonicalPath $TargetDir
Assert-SafeTargetDir -CanonicalTarget $TargetDir -CanonicalRepo $RepoRoot

# 2. Verify prerequisites before mutating anything
$DotNetExe = Resolve-DotNet10
$DotNetDir = Normalize-CanonicalPath (Split-Path -Parent $DotNetExe)
$ProgramFilesDotNet = if ($env:ProgramFiles) { Normalize-CanonicalPath (Join-Path $env:ProgramFiles "dotnet") } else { "" }
$IsProgramFilesDotNet = (-not [string]::IsNullOrEmpty($ProgramFilesDotNet)) -and ($DotNetDir -ieq $ProgramFilesDotNet)

Write-Host "==> Installing Antigravity Computer Use v3 to: $TargetDir" -ForegroundColor Cyan
Write-Host "==> Source repository: $RepoRoot" -ForegroundColor DarkCyan
Write-Host "==> Using dotnet: $DotNetExe" -ForegroundColor DarkCyan
Test-NodePrerequisite

$runningProcs = @(Find-RunningServerProcesses -CanonicalTarget $TargetDir)
$hadRunningTarget = $false
if ($runningProcs.Count -gt 0) {
    $pidSummary = ($runningProcs | ForEach-Object { "$($_.Name) (PID $($_.Id))" }) -join ", "
    $targetProcs = @($runningProcs | Where-Object { $_.IsTarget })
    if ($targetProcs.Count -gt 0) {
        $hadRunningTarget = $true
    }
    if ($StopRunning -and $targetProcs.Count -gt 0) {
        $targetPidSummary = ($targetProcs | ForEach-Object { "$($_.Name) (PID $($_.Id))" }) -join ", "
        Write-Host "==> Stopping running server process(es) in TargetDir: $targetPidSummary" -ForegroundColor Yellow
        foreach ($rp in $targetProcs) {
            try {
                Stop-Process -Id $rp.Id -Force -ErrorAction Stop
            } catch {
                Write-Warning "Failed to stop PID $($rp.Id): $($_.Exception.Message)"
            }
        }
        Start-Sleep -Milliseconds 400
    } else {
        Write-Warning "Active ComputerUseServer / legacy server.py detected: $pidSummary. Locked binaries will be moved aside during upgrade; you MUST fully restart Antigravity afterwards to load the updated binary."
    }
}

# 3. Build in an isolated temporary staging directory BEFORE touching TargetDir
$srcDir = Join-Path $RepoRoot "src"
$csproj = Join-Path $srcDir "ComputerUseServer.csproj"
if (-not (Test-Path -LiteralPath $csproj)) {
    throw "Project file not found: $csproj"
}

$stagingRoot = [System.IO.Path]::GetFullPath((Join-Path ([System.IO.Path]::GetTempPath()) ("agycomputer_stage_" + [Guid]::NewGuid().ToString("N"))))
$stagingSrc = Join-Path $stagingRoot "src"
$stagingBin = Join-Path $stagingRoot "bin"
$prevDotNetRoot = $env:DOTNET_ROOT
$movedLocked = $false

try {
    New-Item -ItemType Directory -Path $stagingSrc -Force | Out-Null
    New-Item -ItemType Directory -Path $stagingBin -Force | Out-Null

    # Copy only ComputerUseServer.csproj and *.cs (strictly excluding repo src\obj and src\bin)
    # into staging so existing local build artifacts in src\obj\ never collide with MSBuild (CS0579).
    Copy-Item -LiteralPath $csproj -Destination (Join-Path $stagingSrc "ComputerUseServer.csproj") -Force
    Get-ChildItem -LiteralPath $srcDir -Filter "*.cs" -File -ErrorAction Stop | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $stagingSrc $_.Name) -Force
    }

    $stagedCsproj = Join-Path $stagingSrc "ComputerUseServer.csproj"

    Write-Host "==> Building ComputerUseServer.exe (Release) in temporary staging directory..." -ForegroundColor Cyan
    $env:DOTNET_ROOT = $DotNetDir

    $prevEap = $ErrorActionPreference
    try {
        $ErrorActionPreference = "Continue"
        & $DotNetExe build $stagedCsproj -c Release -o $stagingBin --nologo
        $buildExit = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prevEap
    }

    if ($buildExit -ne 0) {
        throw "dotnet build failed with exit code $buildExit. Target directory '$TargetDir' was not modified."
    }

    $stagedExe = Join-Path $stagingBin "ComputerUseServer.exe"
    if (-not (Test-Path -LiteralPath $stagedExe)) {
        throw "Build succeeded but expected output '$stagedExe' was not produced."
    }

    # 4. Prepare TargetDir and swap built binaries FIRST (rolls back cleanly if move or copy fails)
    New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null
    $swapResult = Swap-StagedBinaries -StagingBinDir $stagingBin -CanonicalTarget $TargetDir
    $movedLocked = [bool]$swapResult.MovedLocked
    $retainedBackupDir = $swapResult.BackupDir

    # 5. Opportunistically clean up older .bin_old_* backups AFTER the new swap succeeded
    Get-ChildItem -LiteralPath $TargetDir -Directory -Filter ".bin_old_*" -ErrorAction SilentlyContinue | ForEach-Object {
        $dirFull = [System.IO.Path]::GetFullPath($_.FullName)
        if ([string]::IsNullOrEmpty($retainedBackupDir) -or ($dirFull -ine $retainedBackupDir)) {
            Remove-Item -LiteralPath $dirFull -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    # 6. Copy bundle directories & files cleanly without nesting (do not copy src/ or Python caches at runtime)
    foreach ($folder in @("assets", "docs", "repl", "rules", "scripts")) {
        $srcPath = Join-Path $RepoRoot $folder
        $dstPath = Join-Path $TargetDir $folder
        if (Test-Path -LiteralPath $srcPath) {
            if (Test-Path -LiteralPath $dstPath) {
                Remove-Item -LiteralPath $dstPath -Recurse -Force
            }
            Copy-Item -LiteralPath $srcPath -Destination $dstPath -Recurse -Force
            Get-ChildItem -LiteralPath $dstPath -Directory -Filter "__pycache__" -Recurse -ErrorAction SilentlyContinue |
                Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
            Get-ChildItem -LiteralPath $dstPath -File -Filter "*.pyc" -Recurse -ErrorAction SilentlyContinue |
                Remove-Item -Force -ErrorAction SilentlyContinue
        }
    }

    # Sync only skills shipped by this repository so third-party/user skills in TargetDir\skills are preserved
    $srcSkillsRoot = Join-Path $RepoRoot "skills"
    $dstSkillsRoot = Join-Path $TargetDir "skills"
    if (Test-Path -LiteralPath $srcSkillsRoot) {
        New-Item -ItemType Directory -Path $dstSkillsRoot -Force | Out-Null
        Get-ChildItem -LiteralPath $srcSkillsRoot -Directory -ErrorAction SilentlyContinue | ForEach-Object {
            $dstSkill = Join-Path $dstSkillsRoot $_.Name
            if (Test-Path -LiteralPath $dstSkill) {
                Remove-Item -LiteralPath $dstSkill -Recurse -Force
            }
            Copy-Item -LiteralPath $_.FullName -Destination $dstSkill -Recurse -Force
        }
        Get-ChildItem -LiteralPath $srcSkillsRoot -File -ErrorAction SilentlyContinue | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $dstSkillsRoot $_.Name) -Force
        }
    }

    # Remove legacy copied src/ directory from older installs if present
    $legacyTargetSrc = Join-Path $TargetDir "src"
    if ((Test-Path -LiteralPath $legacyTargetSrc) -and (Test-Path -LiteralPath (Join-Path $legacyTargetSrc "ComputerUseServer.csproj"))) {
        Remove-Item -LiteralPath $legacyTargetSrc -Recurse -Force -ErrorAction SilentlyContinue
    }

    foreach ($file in @("plugin.json", "server.py", "LICENSE", "README.md")) {
        $srcFile = Join-Path $RepoRoot $file
        if (Test-Path -LiteralPath $srcFile) {
            Copy-Item -LiteralPath $srcFile -Destination (Join-Path $TargetDir $file) -Force
        }
    }

    # 7. Backup & merge mcp_config.json (preserve user custom env keys; write UTF-8 without BOM)
    $binDir = [System.IO.Path]::GetFullPath((Join-Path $TargetDir "bin"))
    $exePath = Join-Path $binDir "ComputerUseServer.exe"
    $exeForward = $exePath -replace '\\', '/'
    $mcpPath = Join-Path $TargetDir "mcp_config.json"

    $mcpConfigObj = [ordered]@{}
    $existingMcpServers = [ordered]@{}
    $serverEntry = [ordered]@{}
    $preservedEnv = [ordered]@{}
    if (Test-Path -LiteralPath $mcpPath) {
        $bakPath = Join-Path $TargetDir "mcp_config.json.bak"
        Copy-Item -LiteralPath $mcpPath -Destination $bakPath -Force
        Write-Host "==> Backed up existing mcp_config.json to: $bakPath" -ForegroundColor DarkCyan
        try {
            $existingRaw = Get-Content -LiteralPath $mcpPath -Raw -Encoding UTF8
            $existingJson = $existingRaw | ConvertFrom-Json
            if ($existingJson) {
                $mcpConfigObj = ConvertTo-OrderedHashtable $existingJson
                if ($mcpConfigObj.Contains("mcpServers") -and $null -ne $mcpConfigObj["mcpServers"]) {
                    $existingMcpServers = ConvertTo-OrderedHashtable $mcpConfigObj["mcpServers"]
                    if ($existingMcpServers.Contains("computer-use-desktop") -and $null -ne $existingMcpServers["computer-use-desktop"]) {
                        $serverEntry = ConvertTo-OrderedHashtable $existingMcpServers["computer-use-desktop"]
                        if ($serverEntry.Contains("env") -and $null -ne $serverEntry["env"]) {
                            $preservedEnv = ConvertTo-OrderedHashtable $serverEntry["env"]
                        }
                    }
                }
            }
        } catch {
            Write-Warning "Existing mcp_config.json could not be parsed ($($_.Exception.Message)); backup kept at '$bakPath' and fresh config written."
            $mcpConfigObj = [ordered]@{}
            $existingMcpServers = [ordered]@{}
            $serverEntry = [ordered]@{}
            $preservedEnv = [ordered]@{}
        }
    }

    if (-not $IsProgramFilesDotNet) {
        $preservedEnv["DOTNET_ROOT"] = ($DotNetDir -replace '\\', '/')
    } elseif ($preservedEnv.Contains("DOTNET_ROOT")) {
        $preservedEnv.Remove("DOTNET_ROOT")
    }

    $serverEntry["command"] = $exeForward
    $serverEntry["args"] = @("--mcp")
    if ($preservedEnv.Count -gt 0) {
        $serverEntry["env"] = $preservedEnv
    } elseif ($serverEntry.Contains("env")) {
        $serverEntry.Remove("env")
    }

    # Ensure frequently used tools default to eager loading while preserving any user-customized tools settings.
    $toolsEntry = [ordered]@{}
    if ($serverEntry.Contains("tools") -and $null -ne $serverEntry["tools"]) {
        $toolsEntry = ConvertTo-OrderedHashtable $serverEntry["tools"]
    }
    foreach ($eagerTool in @("computer_js", "computer_get_window_state", "computer_wait")) {
        if (-not $toolsEntry.Contains($eagerTool) -or $null -eq $toolsEntry[$eagerTool]) {
            $toolsEntry[$eagerTool] = [ordered]@{ "eager" = $true }
        }
    }
    $serverEntry["tools"] = $toolsEntry

    $existingMcpServers["computer-use-desktop"] = $serverEntry
    $mcpConfigObj["mcpServers"] = $existingMcpServers
    $mcpConfigJson = $mcpConfigObj | ConvertTo-Json -Depth 10
    [System.IO.File]::WriteAllText($mcpPath, $mcpConfigJson + "`n", (New-Object System.Text.UTF8Encoding($false)))

    # 8. Run self-test and report explicit PASS/FAIL diagnostics
    Write-Host "==> Running self-test..." -ForegroundColor Cyan
    $prevEap = $ErrorActionPreference
    $prevConsoleEnc = $null
    try {
        $ErrorActionPreference = "Continue"
        try {
            $prevConsoleEnc = [Console]::OutputEncoding
            [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        } catch { }
        $selfTestLines = & $exePath self-test
        $selfTestExit = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prevEap
        if ($null -ne $prevConsoleEnc) {
            try { [Console]::OutputEncoding = $prevConsoleEnc } catch { }
        }
    }

    $selfTestText = ($selfTestLines -join "`n").Trim()
    if (-not [string]::IsNullOrEmpty($selfTestText)) {
        Write-Host $selfTestText
    }

    $parsedSelfTest = $null
    try {
        if (-not [string]::IsNullOrEmpty($selfTestText)) {
            $parsedSelfTest = $selfTestText | ConvertFrom-Json
        }
    } catch { }

    if ($null -ne $parsedSelfTest) {
        $wgcOk = [bool]$parsedSelfTest.wgcSupported -and [bool]$parsedSelfTest.wgcDeviceReady
        $uiaOk = [bool]$parsedSelfTest.uiaAvailable
        $ocrOk = [bool]$parsedSelfTest.ocrAvailable
        $nodeOk = [bool]$parsedSelfTest.nodeReplAvailable
        $ocrLang = [string]$parsedSelfTest.ocrLanguage

        Write-Host ("==> Self-test probes: WGC={0}, UIA={1}, WindowsOCR={2} ({3}), NodeREPL={4}" -f `
            $(if ($wgcOk) { "PASS" } else { "FAIL" }), `
            $(if ($uiaOk) { "PASS" } else { "FAIL" }), `
            $(if ($ocrOk) { "PASS" } else { "WARN" }), `
            $(if ([string]::IsNullOrWhiteSpace($ocrLang)) { "none" } else { $ocrLang }), `
            $(if ($nodeOk) { "PASS" } else { "WARN" })) -ForegroundColor $(if ($selfTestExit -eq 0 -and $wgcOk -and $uiaOk) { "Cyan" } else { "Yellow" })

        if (-not $ocrOk) {
            Write-Warning "Windows OCR pack is not available. For Korean/English OCR support, install the Windows OCR language pack in Windows Settings -> Time & language -> Language & region -> Language options (Korean / English)."
        } elseif ($ocrLang -notmatch '(?i)^ko\b') {
            Write-Host "Note: Active Windows OCR language is '$ocrLang'. If you read Korean UI/games, install the Korean OCR language pack in Windows Settings -> Time & language -> Language & region." -ForegroundColor DarkYellow
        }
        if (-not $nodeOk) {
            Write-Warning "Node.js REPL probe did not pass. Native MCP tools work, but computer_js requires Node.js 20+ on PATH."
        }
    }

    if ($selfTestExit -ne 0) {
        Write-Host "==> Self-test FAILED (exit code $selfTestExit)." -ForegroundColor Red
        Write-Warning "Updated binaries and mcp_config.json are already installed in '$TargetDir' (self-test runs after install)."
        $bakConfigPath = Join-Path $TargetDir "mcp_config.json.bak"
        if (Test-Path -LiteralPath $bakConfigPath) {
            Write-Warning "Previous mcp_config.json backup is kept at: $bakConfigPath"
        }
        if (-not [string]::IsNullOrEmpty($retainedBackupDir) -and (Test-Path -LiteralPath $retainedBackupDir)) {
            Write-Warning "Previous locked binaries backup is kept at: $retainedBackupDir"
        }
        throw "ComputerUseServer.exe self-test failed with exit code $selfTestExit (files in '$TargetDir' were already updated)."
    } else {
        Write-Host "==> Self-test PASSED (exit code 0)." -ForegroundColor Green
    }
}
finally {
    if ($null -eq $prevDotNetRoot) {
        Remove-Item Env:DOTNET_ROOT -ErrorAction SilentlyContinue
    } else {
        $env:DOTNET_ROOT = $prevDotNetRoot
    }
    if (Test-Path -LiteralPath $stagingRoot) {
        Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($movedLocked -or $hadRunningTarget) {
    Write-Host "`nIMPORTANT: A running ComputerUseServer process was detected during upgrade (locked binaries moved to .bin_old_*)." -ForegroundColor Yellow
    Write-Host "You MUST fully restart Antigravity (close all Antigravity windows and reopen it) to load the newly built binary." -ForegroundColor Yellow
}
Write-Host "`nDone! Fully restart Antigravity to load all 22 MCP tools (starting a new chat alone will NOT reload the MCP server binary)." -ForegroundColor Green
