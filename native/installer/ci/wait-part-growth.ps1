param([string]$Directory, [int]$TimeoutSec = 45)

$pattern = 'VibeUsage-??????.part'
$deadline = (Get-Date).AddSeconds($TimeoutSec)
$reader = $null
$first = $null
try {
    do {
        if (-not $reader) {
            $part = Get-ChildItem -LiteralPath $Directory -Filter $pattern -File |
                Where-Object Name -cmatch '^VibeUsage-[a-zA-Z0-9]{6}\.part$' | Select-Object -First 1
            if ($part) {
                # NTFS directory listings can retain the creation size while the writer is open.
                $reader = [IO.File]::Open($part.FullName, 'Open', 'Read', 'ReadWrite, Delete')
            }
        }
        if ($reader) {
            $length = $reader.Length
            if ($null -ne $first -and $length -gt $first) {
                # Keep a fresh directory sample alongside the handle reading for the CI report.
                $listed = Get-ChildItem -LiteralPath $Directory -Filter $part.Name -File
                return [pscustomobject]@{ Path = $part.FullName; First = $first; Last = $length; Listed = $listed.Length }
            }
            if ($null -eq $first -and $length -gt 0) { $first = $length }
        }
        Start-Sleep -Seconds 2
    } while ((Get-Date) -lt $deadline)
    if (-not $reader) { throw "No $pattern in $Directory within $TimeoutSec s" }
    throw "No growth in $($part.FullName) within $TimeoutSec s (last handle length: $length bytes)"
} finally {
    if ($reader) { $reader.Dispose() }
}
