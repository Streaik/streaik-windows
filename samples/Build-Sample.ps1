[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('DirectByok', 'CloudByok', 'BundledByok', 'AzureAuth')][string]$Sample,
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [string]$GatewayUrl = $(if ($Sample -in 'CloudByok', 'BundledByok') { $env:STREAIK_SAMPLE_GATEWAY_URL }),
    [string]$AgentBackendUrl = $(if ($Sample -in 'CloudByok', 'BundledByok') { $env:STREAIK_SAMPLE_AGENT_BACKEND_URL }),
    [string]$AppAgentsConfig = $env:STREAIK_SAMPLE_APP_AGENTS_CONFIG
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
. (Join-Path $repo 'tools/BuildProperties.ps1')

$build = @(Get-StreaikBuildProperties $GatewayUrl $AgentBackendUrl $AppAgentsConfig)
$project = Join-Path $PSScriptRoot "Streaik.Windows.$Sample/Streaik.Windows.$Sample.csproj"
Push-Location $repo
try {
    dotnet build $project -c $Configuration @build
    if ($LASTEXITCODE -ne 0) { throw "$Sample sample build failed." }
} finally { Pop-Location }
