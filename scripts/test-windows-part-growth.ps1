# Model an NTFS directory entry whose reported size stays at creation time.
# The writer and the probe still operate on the same real, open file.
$ErrorActionPreference = 'Stop'
$directory = [IO.Directory]::CreateTempSubdirectory('vu-part-')
$path = Join-Path $directory.FullName 'VibeUsage-Ab9cD0.part'
$writer = [IO.File]::Open($path, 'CreateNew', 'Write', 'ReadWrite, Delete')
try {
    $entry = Get-ChildItem -LiteralPath $path
    if ($entry.Length -ne 0) { throw 'Expected an empty directory entry' }
    $writer.WriteByte(1)
    $writer.Flush()

    function Get-ChildItem {
        foreach ($item in (Microsoft.PowerShell.Management\Get-ChildItem @args)) {
            if ($item.FullName -eq $path) { $entry } else { $item }
        }
    }
    function Start-Sleep {
        $writer.WriteByte(2)
        $writer.Flush()
        [Threading.Thread]::Sleep(25)
    }
    $sample = & "$PSScriptRoot/../native/installer/ci/wait-part-growth.ps1" $directory.FullName 1
    if ($sample.Path -ne $path -or $sample.First -ne 1 -or $sample.Last -ne 2 -or $sample.Listed -ne 0) {
        throw "Expected the open file to grow from 1 to 2 bytes, got $sample"
    }
} finally {
    $writer.Dispose()
    $directory.Delete($true)
}
