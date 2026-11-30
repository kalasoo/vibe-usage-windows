param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$Version
)

$file = Get-Item -LiteralPath $Installer -ErrorAction Stop
$info = $file.VersionInfo
if ($info.ProductName -cne 'Vibe Usage' -or $info.ProductVersion -cne $Version) {
    throw "Unexpected installer identity: $($info.ProductName) $($info.ProductVersion)"
}
$proof = @{
    name = $file.Name
    product = $info.ProductName
    version = $info.ProductVersion
    sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
}
$proof | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $file.DirectoryName 'installer-info.json') -Encoding utf8NoBOM
