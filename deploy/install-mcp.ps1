<#
Installs the MacRunner MCP server for the current user and adds it to Claude Code. No administrator rights needed.

  powershell -ExecutionPolicy Bypass -File .\install-mcp.ps1                install or upgrade
  powershell -ExecutionPolicy Bypass -File .\install-mcp.ps1 -NoRegister    copy the program only
  powershell -ExecutionPolicy Bypass -File .\install-mcp.ps1 -Uninstall     remove it (saved hosts are kept)
#>
param(
    # Not under AppData: packaged apps such as the Codex and Claude desktop apps get a private copy of that.
    [string]$InstallFolder = (Join-Path $env:USERPROFILE 'MacRunner'),
    [switch]$NoRegister,
    [switch]$Uninstall
)
$ErrorActionPreference = 'Stop'
# Claude Code starts the server from any folder, so the path it is given has to be a full one.
$InstallFolder = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InstallFolder)
$target = Join-Path $InstallFolder 'MacRunner.Mcp.exe'
$claude = Get-Command claude -ErrorAction SilentlyContinue | Select-Object -First 1

function Invoke-Claude([string[]]$Arguments, [switch]$Quiet) {
    # Windows PowerShell turns a program's error output into exceptions under 'Stop'.
    $ErrorActionPreference = 'Continue'
    $output = & $claude @Arguments 2>&1 | ForEach-Object { "$_" }
    if (-not $Quiet) { $output | Out-Host }
    return $LASTEXITCODE
}

# The -e options that carry over the environment variables of the present entry, such as MACRUNNER_HOME.
function Get-EnvironmentOptions {
    $folder = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { $env:USERPROFILE }
    $file = Join-Path $folder '.claude.json'
    if (-not (Test-Path -LiteralPath $file)) { return }
    $text = [IO.File]::ReadAllText($file)
    # The file can hold keys that differ only in case, which plain ConvertFrom-Json refuses.
    if ($PSVersionTable.PSVersion.Major -ge 6) { $config = ConvertFrom-Json $text -AsHashtable }
    else {
        Add-Type -AssemblyName System.Web.Extensions
        $reader = New-Object Web.Script.Serialization.JavaScriptSerializer
        $reader.MaxJsonLength = [int]::MaxValue
        $config = $reader.DeserializeObject($text)
    }
    $servers = $config['mcpServers']
    if (-not $servers -or -not $servers['macrunner']) { return }
    $variables = $servers['macrunner']['env']
    if ($variables) { foreach ($name in $variables.Keys) { '-e'; "$name=$($variables[$name])" } }
}

# A running program cannot be overwritten or deleted, but it can be renamed. Open sessions keep the old copy.
function Move-Aside([string]$Path) {
    if (Test-Path -LiteralPath $Path) { Rename-Item -LiteralPath $Path -NewName ((Split-Path $Path -Leaf) + '.old-' + [guid]::NewGuid().ToString('N').Substring(0, 8)) }
    Get-ChildItem -LiteralPath (Split-Path $Path) -Filter ((Split-Path $Path -Leaf) + '.old-*') -ErrorAction SilentlyContinue |
        Remove-Item -Force -ErrorAction SilentlyContinue
}

if ($Uninstall) {
    if ($claude -and -not $NoRegister) { [void](Invoke-Claude @('mcp', 'remove', '--scope', 'user', 'macrunner')) }
    if (Test-Path -LiteralPath $InstallFolder) { Move-Aside $target }
    Write-Host "MCP server removed. Saved hosts and this computer's key were left in $env:USERPROFILE\.macrunner."
    exit 0
}

$source = Join-Path $PSScriptRoot 'MacRunner.Mcp.exe'
if (-not (Test-Path -LiteralPath $source)) { throw "MacRunner.Mcp.exe was not found in $PSScriptRoot." }
[void](New-Item -ItemType Directory -Force -Path $InstallFolder)
if ($source -ne $target) {
    Copy-Item -LiteralPath $source -Destination "$target.new" -Force
    Unblock-File -LiteralPath "$target.new"
    Move-Aside $target
    Rename-Item -LiteralPath "$target.new" -NewName 'MacRunner.Mcp.exe'
}

$fingerprint = & $target fingerprint
if ($LASTEXITCODE -ne 0) { throw 'The installed MCP server did not start.' }
Write-Host "MCP server installed: $target"
Write-Host "This computer's fingerprint: $fingerprint"

if (-not $NoRegister) {
    $manual = "claude mcp add --scope user macrunner `"$target`""
    if (-not $claude) {
        Write-Host "Claude Code was not found. Once it is installed, run:`n  $manual"
    } else {
        $kept = @(Get-EnvironmentOptions)
        [void](Invoke-Claude @('mcp', 'remove', '--scope', 'user', 'macrunner') -Quiet)
        if ((Invoke-Claude (@('mcp', 'add') + $kept + @('--scope', 'user', 'macrunner', $target))) -ne 0) { throw "Claude Code did not accept the server. Run: $manual" }
        Write-Host 'Added to Claude Code. Sessions started from now on have the tools.'
    }
}

Write-Host 'Next, connect it to a machine that runs the agent:'
Write-Host "  & `"$target`" add-host <name> https://<address>:7444 <agent fingerprint>"
