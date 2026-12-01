<#
.SYNOPSIS
  Builds and installs the Antigravity Computer Use v3 plugin on Windows.
.DESCRIPTION
  Compiles src/ComputerUseServer.csproj (.NET 10 Windows), installs the plugin bundle
  into ~/.gemini/config/plugins/computer-use (or a custom -TargetDir), generates a
  machine-specific mcp_config.json, and runs a quick self-test.
#>
[CmdletBinding()]
param(
    [string]$TargetDir = (Join-Path $env:USERPROFILE ".gemini\config\plugins\computer-use")
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path

function Resolve-DotNet10 {
    $candidates = New-Object System.Collections.Generic.List[string]
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd -and $cmd.Source -and (Test-Path $cmd.Source)) {
        $candidates.Add($cmd.Source)
    }
    $userDotNet = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"
    if ((Test-Path $userDotNet) -and -not $candidates.Contains($userDotNet)) {
        $candidates.Add($userDotNet)
    }

    foreach ($exe in $candidates) {
        try {
            $sdks = & $exe --list-sdks 2>$null
            if ($sdks -match '(?m)^10\.') {
                return $exe
            }
        } catch { }
    }

    throw ".NET 10 SDK (net10.0-windows) was not found on PATH or in $env:USERPROFILE\.dotnet. Install .NET 10 SDK first."
}

$DotNetExe = Resolve-DotNet10
$DotNetDir = Split-Path -Parent $DotNetExe
$IsProgramFilesDotNet = $DotNetDir.TrimEnd('\') -ieq (Join-Path $env:ProgramFiles "dotnet").TrimEnd('\')

Write-Host "==> Installing Antigravity Computer Use v3 to: $TargetDir" -ForegroundColor Cyan
Write-Host "==> Using dotnet: $DotNetExe" -ForegroundColor DarkCyan

if (-not (Get-Command node -ErrorAction SilentlyContinue)) {
    Write-Warning "Node.js not found on PATH. Native MCP tools will work, but computer_js REPL requires Node.js 20+."
}

New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null

# Clean up any leftover staging directories from previous live upgrades
Get-ChildItem -Path $TargetDir -Directory -Filter ".bin_old_*" -ErrorAction SilentlyContinue | ForEach-Object {
    Remove-Item -Path $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
}

# Copy bundle folders & files cleanly (excluding src/bin and src/obj)
foreach ($folder in @("assets", "docs", "repl", "rules", "scripts", "skills", "src")) {
    $srcPath = Join-Path $RepoRoot $folder
    $dstPath = Join-Path $TargetDir $folder
    if (Test-Path $srcPath) {
        if (Test-Path $dstPath) {
            Remove-Item -Path $dstPath -Recurse -Force
        }
        if ($folder -eq "src") {
            New-Item -ItemType Directory -Path $dstPath -Force | Out-Null
            Get-ChildItem $srcPath -File | Copy-Item -Destination $dstPath -Force
        } else {
            Copy-Item -Path $srcPath -Destination $dstPath -Recurse -Force
        }
    }
}

foreach ($file in @("plugin.json", "README.md", "server.py", "LICENSE")) {
    $srcFile = Join-Path $RepoRoot $file
    if (Test-Path $srcFile) {
        Copy-Item -Path $srcFile -Destination (Join-Path $TargetDir $file) -Force
    }
}

# Prepare bin directory safely (handles files locked by an active MCP server process on Windows)
$csproj = Join-Path $RepoRoot "src\ComputerUseServer.csproj"
$binDir = Join-Path $TargetDir "bin"
$movedLocked = $false
$backupDir = Join-Path $TargetDir (".bin_old_" + [DateTime]::UtcNow.ToString("yyyyMMddHHmmss"))

if (Test-Path $binDir) {
    foreach ($f in (Get-ChildItem -Path $binDir -Recurse -File)) {
        try {
            Remove-Item -Path $f.FullName -Force -ErrorAction Stop
        } catch {
            try {
                if (-not (Test-Path $backupDir)) {
                    New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
                }
                $rel = $f.FullName.Substring($binDir.Length).TrimStart('\', '/')
                $destPath = Join-Path $backupDir $rel
                $destParent = Split-Path -Parent $destPath
                if (-not (Test-Path $destParent)) {
                    New-Item -ItemType Directory -Path $destParent -Force | Out-Null
                }
                Move-Item -Path $f.FullName -Destination $destPath -Force -ErrorAction Stop
                $movedLocked = $true
            } catch {
                throw "Cannot replace locked file '$($f.FullName)'. Temporarily disable the 'computer-use' plugin in Antigravity Customizations, re-run install.ps1, then re-enable it."
            }
        }
    }
}
New-Item -ItemType Directory -Path $binDir -Force | Out-Null

Write-Host "==> Building ComputerUseServer.exe (Release)..." -ForegroundColor Cyan
$prevDotNetRoot = $env:DOTNET_ROOT
try {
    $env:DOTNET_ROOT = $DotNetDir
    & $DotNetExe build $csproj -c Release -o $binDir --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed with exit code $LASTEXITCODE"
    }

    # Write portable local mcp_config.json with forward slashes
    $exeForward = (Join-Path $binDir "ComputerUseServer.exe") -replace '\\', '/'
    $serverEntry = [ordered]@{
        command = $exeForward
        args    = @("--mcp")
    }
    if (-not $IsProgramFilesDotNet) {
        $serverEntry["env"] = [ordered]@{
            DOTNET_ROOT = ($DotNetDir -replace '\\', '/')
        }
    }

    $mcpConfig = [ordered]@{
        mcpServers = [ordered]@{
            "computer-use-desktop" = $serverEntry
        }
    } | ConvertTo-Json -Depth 5

    $mcpPath = Join-Path $TargetDir "mcp_config.json"
    [System.IO.File]::WriteAllText($mcpPath, $mcpConfig + "`n", (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "==> Running self-test..." -ForegroundColor Cyan
    & (Join-Path $binDir "ComputerUseServer.exe") self-test
    if ($LASTEXITCODE -ne 0) {
        throw "ComputerUseServer.exe self-test failed with exit code $LASTEXITCODE"
    }
}
finally {
    if ($null -eq $prevDotNetRoot) {
        Remove-Item Env:DOTNET_ROOT -ErrorAction SilentlyContinue
    } else {
        $env:DOTNET_ROOT = $prevDotNetRoot
    }
}

if ($movedLocked) {
    Write-Host "`nNote: An active MCP server was running during upgrade; toggle the 'computer-use' plugin off and back on in Antigravity Customizations to load the newly built binary." -ForegroundColor Yellow
}
Write-Host "`nDone! Restart or toggle the 'computer-use' plugin in Antigravity Customizations to load all 21 MCP tools." -ForegroundColor Green
