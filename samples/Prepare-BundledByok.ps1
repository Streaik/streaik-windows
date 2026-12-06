[CmdletBinding()]
param(
    [string]$GatewayRuntime,
    [string]$AgentsRuntime,
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [string]$GatewayUrl = $env:STREAIK_SAMPLE_GATEWAY_URL,
    [string]$AgentBackendUrl = $env:STREAIK_SAMPLE_AGENT_BACKEND_URL,
    [string]$AppAgentsConfig = $env:STREAIK_SAMPLE_APP_AGENTS_CONFIG
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$siblings = Split-Path -Parent $repo
$project = Join-Path $PSScriptRoot 'Streaik.Windows.BundledByok/Streaik.Windows.BundledByok.csproj'

if ([bool]$GatewayRuntime -ne [bool]$AgentsRuntime) { throw 'Provide both trusted runtime output directories or neither.' }
if ($GatewayRuntime) {
    $GatewayRuntime = (Resolve-Path -LiteralPath $GatewayRuntime).Path
    $AgentsRuntime = (Resolve-Path -LiteralPath $AgentsRuntime).Path
}

function Publish-Runtime([string]$RepoName, [string]$ProjectName, [string]$Destination) {
    $source = Join-Path $siblings $RepoName
    $relativeProject = "samples/$ProjectName/$ProjectName.csproj"
    if (!(Test-Path -LiteralPath (Join-Path $source $relativeProject))) {
        throw "Missing sibling $RepoName. Check it out next to streaik-windows, or supply both trusted standalone publish directories."
    }

    # Resolve each runtime using its own SDK selection, not the desktop's SDK pin.
    Push-Location $source
    try {
        dotnet publish $relativeProject -c Release -p:PublishProfile=Standalone -o $Destination
        if ($LASTEXITCODE -ne 0) { throw "Failed to publish $ProjectName." }
    } finally { Pop-Location }
}

& (Join-Path $PSScriptRoot 'Build-Sample.ps1') -Sample BundledByok -Configuration $Configuration `
    -GatewayUrl $GatewayUrl -AgentBackendUrl $AgentBackendUrl -AppAgentsConfig $AppAgentsConfig
Push-Location $repo
try {
    $target = dotnet msbuild $project "-p:Configuration=$Configuration" -getProperty:TargetDir
    if ($LASTEXITCODE -ne 0 -or !$target -or !(Test-Path -LiteralPath $target -PathType Container)) { throw 'Could not find the sample output.' }
    $target = (Resolve-Path -LiteralPath $target).Path
} finally { Pop-Location }

$stage = Join-Path $target ('.runtimes-stage-' + [guid]::NewGuid().ToString('N'))
$live = Join-Path $target 'runtimes'
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    $gateway = Join-Path $stage 'Gateway'
    $agents = Join-Path $stage 'Agents'
    if ($GatewayRuntime) {
        Copy-Item -LiteralPath $GatewayRuntime -Destination $gateway -Recurse
        Copy-Item -LiteralPath $AgentsRuntime -Destination $agents -Recurse
    } else {
        Publish-Runtime 'streaik-gateway' 'Streaik.Gateway.Windows' $gateway
        Publish-Runtime 'streaik-agents' 'Streaik.Agents.Windows' $agents
    }
    if (!(Test-Path -LiteralPath (Join-Path $gateway 'streaik.Gateway.Windows.exe') -PathType Leaf) -or
        !(Test-Path -LiteralPath (Join-Path $agents 'Streaik.Agents.Windows.exe') -PathType Leaf)) {
        throw 'Expected both Windows standalone executables at the root of their runtime output directories.'
    }
    Set-Content -LiteralPath (Join-Path $gateway 'desktop-empty-headers.json') -Value '{}' -Encoding Ascii
    if (Test-Path -LiteralPath $live) { Remove-Item -LiteralPath $live -Recurse -Force }
    Move-Item -LiteralPath $stage -Destination $live
    Write-Output "Staged Gateway and Agents for $Configuration in $live."
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
