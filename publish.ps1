[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Byok','Entra')][string]$Edition,
    [Parameter(Mandatory)][string]$Output,
    [string]$GatewayZip, [string]$GatewaySha256,
    [string]$AgentsZip, [string]$AgentsSha256,
    [string]$EntraConfig,
    [string]$AppAgentsConfig,
    [ValidatePattern('^(?!(?i:con|prn|aux|nul|com[0-9]|lpt[0-9])$)[A-Za-z][A-Za-z0-9_-]{0,59}$')][string]$ExecutableName,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9 _-]{0,59}$')][string]$DisplayName
)

$ErrorActionPreference = 'Stop'
$Output = [IO.Path]::GetFullPath($Output)
$Zip = "$Output.zip"
if ($AppAgentsConfig) { $AppAgentsConfig = (Resolve-Path -LiteralPath $AppAgentsConfig).Path }
if ((Test-Path -LiteralPath $Output) -or (Test-Path -LiteralPath $Zip)) { throw 'Output must be a new path.' }
if ($Edition -eq 'Byok' -and $EntraConfig) { throw 'Do not supply Entra configuration to the BYOK build.' }
if ($Edition -eq 'Entra' -and ($GatewayZip -or $GatewaySha256 -or $AgentsZip -or $AgentsSha256)) {
    throw 'Entra cannot include local runtimes.'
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
        $build = @('-p:StreaikEdition=' + $Edition)
        if ($AppAgentsConfig) { $build += '-p:StreaikAppAgentsConfig=' + $AppAgentsConfig }
        if ($ExecutableName) { $build += '-p:StreaikExeName=' + $ExecutableName }
        if ($DisplayName) { $build += '-p:StreaikDisplayName=' + $DisplayName }
        elseif ($ExecutableName) { $build += '-p:StreaikDisplayName=' + $ExecutableName }
        dotnet publish src/Streaik.Windows/Streaik.Windows.csproj -c Release @build -o $package
        if ($LASTEXITCODE -ne 0) { throw 'WinUI publish failed.' }
    } finally { Pop-Location }

    if ($Edition -eq 'Byok') {
        $gateway = Join-Path $package 'runtimes/Gateway'
        Copy-Runtime $GatewayZip $GatewaySha256 $gateway 'streaik.Gateway.Windows.exe'
        Copy-Runtime $AgentsZip $AgentsSha256 (Join-Path $package 'runtimes/Agents') 'Streaik.Agents.Windows.exe'
        Set-Content -LiteralPath (Join-Path $gateway 'desktop-empty-headers.json') -Value '{}' -Encoding Ascii
    } else {
        if (!$EntraConfig) { throw 'Supply an Entra deployment configuration.' }
        $config = Get-Content -Raw -LiteralPath $EntraConfig | ConvertFrom-Json
        $settings = [ordered]@{}
        foreach ($name in 'tenantId','clientId','gatewayBase','agentsBase','gatewayScope','agentsScope') {
            if ([string]::IsNullOrWhiteSpace($config.$name)) { throw "Missing Entra configuration: $name." }
            $settings[$name] = $config.$name
        }
        $settings | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $package 'entra.json') -Encoding Ascii
        if ((Test-Path (Join-Path $package 'runtimes/Gateway')) -or (Test-Path (Join-Path $package 'runtimes/Agents'))) {
            throw 'Entra output unexpectedly contains a local runtime.'
        }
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
