function ConvertTo-MSBuildPropertyValue([string]$Value) {
    # Keep URL escapes and MSBuild's command-line property separators literal.
    $Value.Replace('%', '%25').Replace(';', '%3B').Replace(',', '%2C')
}

function Get-StreaikBuildProperties([string]$GatewayUrl, [string]$AgentBackendUrl, [string]$AppAgentsConfig) {
    if (![string]::IsNullOrWhiteSpace($GatewayUrl)) {
        '-p:StreaikGatewayUrl=' + (ConvertTo-MSBuildPropertyValue $GatewayUrl)
    }
    if (![string]::IsNullOrWhiteSpace($AgentBackendUrl)) {
        '-p:StreaikAgentBackendUrl=' + (ConvertTo-MSBuildPropertyValue $AgentBackendUrl)
    }
    if (![string]::IsNullOrWhiteSpace($AppAgentsConfig)) {
        $path = (Resolve-Path -LiteralPath $AppAgentsConfig -ErrorAction Stop).Path
        '-p:StreaikAppAgentsConfig=' + (ConvertTo-MSBuildPropertyValue $path)
    }
}
