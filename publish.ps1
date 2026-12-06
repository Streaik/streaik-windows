[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Byok','CloudByok','DirectByok','Entra')][string]$Edition,
    [Parameter(Mandatory)][string]$Output,
    [string]$GatewayZip, [string]$GatewaySha256,
    [string]$AgentsZip, [string]$AgentsSha256,
    [string]$EntraConfig,
    [string]$AppAgentsConfig,
    [ValidatePattern('^(?!(?i:con|prn|aux|nul|com[0-9]|lpt[0-9])$)[A-Za-z][A-Za-z0-9_-]{0,59}$')][string]$ExecutableName,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9 _-]{0,59}$')][string]$DisplayName,
    [string]$GatewayUrl, [string]$AgentBackendUrl
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'tools/BuildProperties.ps1')
$Output = [IO.Path]::GetFullPath($Output)
$Zip = "$Output.zip"
if ((Test-Path -LiteralPath $Output) -or (Test-Path -LiteralPath $Zip)) { throw 'Output must be a new path.' }
if ($Edition -ne 'Entra' -and $EntraConfig) { throw 'Do not supply Entra configuration to a BYOK build.' }
if ($Edition -ne 'Byok' -and ($GatewayZip -or $GatewaySha256 -or $AgentsZip -or $AgentsSha256)) {
    throw "$Edition cannot include bundled runtimes."
}
if ($Edition -notin 'CloudByok', 'Byok' -and ($PSBoundParameters.ContainsKey('GatewayUrl') -or $PSBoundParameters.ContainsKey('AgentBackendUrl'))) {
    throw '-GatewayUrl and -AgentBackendUrl apply only to CloudByok and Byok. Entra endpoints belong in -EntraConfig.'
}

$build = @('-p:StreaikEdition=' + $Edition)
$build += @(Get-StreaikBuildProperties $GatewayUrl $AgentBackendUrl $AppAgentsConfig)
if ($ExecutableName) { $build += '-p:StreaikExeName=' + $ExecutableName }
if ($DisplayName) { $build += '-p:StreaikDisplayName=' + $DisplayName }
elseif ($ExecutableName) { $build += '-p:StreaikDisplayName=' + $ExecutableName }

if ($Edition -eq 'Entra') {
    if (!$EntraConfig) { throw 'Supply an Entra deployment configuration.' }
    $config = Get-Content -Raw -LiteralPath $EntraConfig | ConvertFrom-Json
    $entraSettings = [ordered]@{}
    foreach ($name in 'tenantId','clientId','gatewayBase','gatewayScope') {
        if ([string]::IsNullOrWhiteSpace($config.$name)) { throw "Missing Entra configuration: $name." }
        $entraSettings[$name] = $config.$name
    }
    $hasAgentBase = ![string]::IsNullOrWhiteSpace($config.agentsBase)
    $hasAgentScope = ![string]::IsNullOrWhiteSpace($config.agentsScope)
    if ($hasAgentBase -ne $hasAgentScope) { throw 'Configure both agentsBase and agentsScope, or omit both.' }
    if ($hasAgentBase) {
        $entraSettings['agentsBase'] = $config.agentsBase
        $entraSettings['agentsScope'] = $config.agentsScope
    }
}

function Copy-Runtime([string]$Archive, [string]$Digest, [string]$Destination, [string]$Executable) {
    if (!$Archive -or $Digest -notmatch '^[0-9a-fA-F]{64}$') { throw "Supply a pinned ZIP and SHA-256 for $Executable." }
    if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ne $Digest) { throw "SHA-256 mismatch for $Executable." }
    Expand-Archive -LiteralPath $Archive -DestinationPath $Destination
    if (!(Test-Path -LiteralPath (Join-Path $Destination $Executable) -PathType Leaf)) {
        throw "Expected $Executable at the root of its runtime archive."
    }
}

$stage = Join-Path ([IO.Path]::GetTempPath()) ('streaik-publish-' + [guid]::NewGuid().ToString('N'))
$package = Join-Path $stage 'package'
$archiveOut = Join-Path $stage 'edition.zip'
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    Push-Location $PSScriptRoot
    try {
        dotnet publish src/Streaik.Windows/Streaik.Windows.csproj -c Release @build -o $package
        if ($LASTEXITCODE -ne 0) { throw 'WinUI publish failed.' }
    } finally { Pop-Location }

    if ($Edition -eq 'Byok') {
        $gateway = Join-Path $package 'runtimes/Gateway'
        Copy-Runtime $GatewayZip $GatewaySha256 $gateway 'streaik.Gateway.Windows.exe'
        Copy-Runtime $AgentsZip $AgentsSha256 (Join-Path $package 'runtimes/Agents') 'Streaik.Agents.Windows.exe'
        Set-Content -LiteralPath (Join-Path $gateway 'desktop-empty-headers.json') -Value '{}' -Encoding Ascii
    } elseif ($Edition -eq 'Entra') {
        $entraSettings | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $package 'entra.json') -Encoding Ascii
    }
    if ($Edition -ne 'Byok' -and ((Test-Path (Join-Path $package 'runtimes/Gateway')) -or (Test-Path (Join-Path $package 'runtimes/Agents')))) {
        throw "$Edition output unexpectedly contains a bundled runtime."
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($package, $archiveOut)
    New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($Output)) -Force | Out-Null
    Move-Item -LiteralPath $package -Destination $Output
    Move-Item -LiteralPath $archiveOut -Destination $Zip
    Write-Output "Published $Edition to $Output and $Zip."
} finally {
    Remove-Item -LiteralPath $stage -Recurse -Force
}
