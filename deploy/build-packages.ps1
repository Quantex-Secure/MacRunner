<#
Builds the two installable packages in publish\packages:

  macrunner-mcp-windows.zip    the MCP server, for the PC      (install-mcp.ps1)
  macrunner-agent-mac.zip      the agent, for the Mac          (install-agent.sh; Apple Silicon and Intel)

Neither computer needs .NET installed.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$output = Join-Path $root 'publish\packages'

function Publish-Project([string]$Project, [string]$Rid) {
    $built = Join-Path $output "build\$Project-$Rid"
    & dotnet publish (Join-Path $root "src\$Project") -c Release -r $Rid --self-contained -p:PublishSingleFile=true -p:DebugType=none -o $built --nologo -v quiet | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$Project did not build for $Rid." }
    return $built
}

# Files maps each name in the package to the file it comes from.
function New-Package([string]$Name, [Collections.IDictionary]$Files) {
    $folder = Join-Path $output $Name
    if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force }
    [void](New-Item -ItemType Directory -Force -Path $folder)
    foreach ($file in $Files.Keys) { Copy-Item -LiteralPath $Files[$file] -Destination (Join-Path $folder $file) }
    Compress-Archive -Path (Join-Path $folder '*') -DestinationPath "$folder.zip" -Force
    Write-Host ('{0}  {1:N0} MB' -f "$folder.zip", ((Get-Item -LiteralPath "$folder.zip").Length / 1MB))
}

$macScript = Join-Path $PSScriptRoot 'install-agent.sh'
if ([IO.File]::ReadAllText($macScript).Contains("`r")) { throw 'install-agent.sh has Windows line endings and would not run on a Mac.' }

New-Package 'macrunner-mcp-windows' @{
    'MacRunner.Mcp.exe' = Join-Path (Publish-Project 'MacRunner.Mcp' 'win-x64') 'MacRunner.Mcp.exe'
    'install-mcp.ps1'   = Join-Path $PSScriptRoot 'install-mcp.ps1'
    'LICENSE.txt'       = Join-Path $root 'LICENSE'
}
New-Package 'macrunner-agent-mac' @{
    # Named after what "uname -m" prints on each kind of Mac.
    'MacRunner.Agent-arm64'  = Join-Path (Publish-Project 'MacRunner.Agent' 'osx-arm64') 'MacRunner.Agent'
    'MacRunner.Agent-x86_64' = Join-Path (Publish-Project 'MacRunner.Agent' 'osx-x64') 'MacRunner.Agent'
    'install-agent.sh'       = $macScript
    'LICENSE.txt'            = Join-Path $root 'LICENSE'
}
