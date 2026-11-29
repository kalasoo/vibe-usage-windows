# Wait for this command, not for every descendant (NSIS can relaunch an app).
# ArgumentList keeps paths and UI Automation names with spaces intact.
function Invoke-TimedCommand([string]$File, [string[]]$Arguments, [int]$TimeoutSec, [string]$WaitingFor, [switch]$AllowFailure) {
    $start = [Diagnostics.ProcessStartInfo]::new($File)
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }
    $p = [Diagnostics.Process]::Start($start)
    try {
        $p.StandardInput.Close()
        if (-not $p.WaitForExit($TimeoutSec * 1000)) {
            $p.Kill($true)
            throw "Timed out after ${TimeoutSec}s waiting for $WaitingFor ($File, pid $($p.Id))"
        }
        if ($AllowFailure) { return $p.ExitCode }
        if ($p.ExitCode -ne 0) { throw "$WaitingFor failed ($File exited $($p.ExitCode))" }
    } finally { $p.Dispose() }
}
