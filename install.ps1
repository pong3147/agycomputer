<#
.SYNOPSIS
  Builds and installs the Antigravity Computer Use v3 plugin on Windows.
.DESCRIPTION
  Compiles src/ComputerUseServer.csproj (.NET 10 Windows), installs the plugin bundle
  into ~/.gemini/config/plugins/computer-use (or a custom -TargetDir), generates a # sanitize: allow Antigravity standard global plugin root
  machine-specific mcp_config.json, and runs a quick self-test.
#>
[CmdletBinding()]
param(
    [string]$TargetDir = (Join-Path $env:USERPROFILE ".gemini\config\plugins\computer-use")
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path

Write-Host "==> Installing Antigravity Computer Use v3 to: $TargetDir" -ForegroundColor Cyan

# Check prerequisites
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw ".NET SDK (net10.0-windows) is required. Install from https://dotnet.microsoft.com/download"
}
if (-not (Get-Command node -ErrorAction SilentlyContinue)) {
    Write-Warning "Node.js not found on PATH. Native MCP tools will work, but computer_js REPL requires Node.js 20+."
}

New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null

# Copy bundle folders & files
foreach ($folder in @("assets", "docs", "repl", "rules", "scripts", "skills", "src")) {
    $srcPath = Join-Path $RepoRoot $folder
    $dstPath = Join-Path $TargetDir $folder
    if (Test-Path $srcPath) {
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

# Build native .NET 10 binary into <TargetDir>/bin
$csproj = Join-Path $TargetDir "src\ComputerUseServer.csproj"
$binDir = Join-Path $TargetDir "bin"
Write-Host "==> Building ComputerUseServer.exe (Release)..." -ForegroundColor Cyan
dotnet build $csproj -c Release -o $binDir --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE"
}

# Write portable local mcp_config.json with forward slashes
$exeForward = (Join-Path $binDir "ComputerUseServer.exe") -replace '\\', '/'
$mcpConfig = @{
    mcpServers = @{
        "computer-use-desktop" = @{
            command = $exeForward
            args    = @("--mcp")
        }
    }
} | ConvertTo-Json -Depth 4

$mcpPath = Join-Path $TargetDir "mcp_config.json"
[System.IO.File]::WriteAllText($mcpPath, $mcpConfig + "`n", (New-Object System.Text.UTF8Encoding($false)))

Write-Host "==> Running self-test..." -ForegroundColor Cyan
& (Join-Path $binDir "ComputerUseServer.exe") self-test

Write-Host "`nDone! Restart or toggle the 'computer-use' plugin in Antigravity Customizations to load all 21 MCP tools." -ForegroundColor Green
