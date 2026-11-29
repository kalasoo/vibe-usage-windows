param([string]$CandidateVersion)
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot 'windows-build-paths.ps1')
. (Join-Path $PSScriptRoot 'windows-build-tools.ps1')
. (Join-Path $PSScriptRoot 'windows-rust-paths.ps1')
Initialize-VibeBuildTools
$buildPaths = Resolve-VibeBuildPaths -Workspace (Join-Path $PSScriptRoot '..')
if (-not $buildPaths.ExplicitTarget) {
  $env:CARGO_TARGET_DIR = $buildPaths.TargetDirectory
}

$bundles = if ($env:TAURI_BUNDLES) { $env:TAURI_BUNDLES } else { "nsis" }
$buildArgs = @("tauri", "build", "--bundles", $bundles)
if ($env:TAURI_FEATURES) {
  $buildArgs += @("--features", $env:TAURI_FEATURES)
}
if ($env:VIBE_USAGE_BUILD_KIND -eq "external-test") {
  $buildArgs += @("--config", "src-tauri/tauri.external-test.conf.json")
}
$certThumbprint = $env:WINDOWS_CODESIGN_CERT_THUMBPRINT
$useSignPath = [bool]$env:SIGNPATH_API_TOKEN
$allowUntrustedSignature = $env:SIGNPATH_ALLOW_UNTRUSTED_SIGNATURE -match '^(1|true|yes|on)$'
$signingEnabled = $false
$tempFiles = @()

if (-not $useSignPath -and -not $certThumbprint -and $env:WINDOWS_CODESIGN_PFX_BASE64) {
  if (-not $env:WINDOWS_CODESIGN_PFX_PASSWORD) {
    throw "WINDOWS_CODESIGN_PFX_PASSWORD is required when WINDOWS_CODESIGN_PFX_BASE64 is set."
  }

  $pfxPath = Join-Path ([System.IO.Path]::GetTempPath()) "vibe-usage-codesign-$PID.pfx"
  [System.IO.File]::WriteAllBytes($pfxPath, [Convert]::FromBase64String($env:WINDOWS_CODESIGN_PFX_BASE64))
  $tempFiles += $pfxPath

  $password = ConvertTo-SecureString $env:WINDOWS_CODESIGN_PFX_PASSWORD -AsPlainText -Force
  $cert = Import-PfxCertificate -FilePath $pfxPath -CertStoreLocation Cert:\CurrentUser\My -Password $password
  if (-not $cert) {
    throw "Failed to import Windows code signing certificate."
  }
  $certThumbprint = $cert.Thumbprint
}

if ($useSignPath) {
  $signingConfigPath = Join-Path ([System.IO.Path]::GetTempPath()) "tauri-signpath-$PID.json"
  $signPathScript = Join-Path $PSScriptRoot "signpath-tauri-sign.ps1"
  $signingConfig = @{
    bundle = @{
      windows = @{
        digestAlgorithm = "sha256"
        signCommand = @{
          cmd = "pwsh"
          args = @(
            "-NoProfile",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            $signPathScript,
            "%1"
          )
        }
      }
    }
  } | ConvertTo-Json -Depth 10
  Set-Content -LiteralPath $signingConfigPath -Value $signingConfig -Encoding UTF8
  $tempFiles += $signingConfigPath
  $buildArgs += @("--config", $signingConfigPath)
  $signingEnabled = $true
  Write-Host "== Windows code signing enabled: SignPath =="
} elseif ($certThumbprint) {
  $timestampUrl = if ($env:WINDOWS_CODESIGN_TIMESTAMP_URL) {
    $env:WINDOWS_CODESIGN_TIMESTAMP_URL
  } else {
    "http://timestamp.digicert.com"
  }
  $signingConfigPath = Join-Path ([System.IO.Path]::GetTempPath()) "tauri-signing-$PID.json"
  $signingConfig = @{
    bundle = @{
      windows = @{
        digestAlgorithm = "sha256"
        certificateThumbprint = $certThumbprint
        timestampUrl = $timestampUrl
      }
    }
  } | ConvertTo-Json -Depth 5
  Set-Content -LiteralPath $signingConfigPath -Value $signingConfig -Encoding UTF8
  $tempFiles += $signingConfigPath
  $buildArgs += @("--config", $signingConfigPath)
  $signingEnabled = $true
  Write-Host "== Windows code signing enabled =="
} else {
  Write-Host "== Windows code signing disabled: no certificate configured =="
}

try {
  if ($CandidateVersion) {
    if ($CandidateVersion -notmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$' -or
        $env:VIBE_USAGE_BUILD_KIND -notin 'release-candidate', 'fallback') {
      throw 'Version overrides require an X.Y.Z candidate or fallback build.'
    }
    $overlay = @{ version = $CandidateVersion }
    if ($env:VIBE_USAGE_BUILD_KIND -eq 'fallback') {
      $overlay.bundle = @{ windows = @{ nsis = @{ installerHooks = 'windows/fallback-hooks.nsh' } } }
    }
    $config = Join-Path ([IO.Path]::GetTempPath()) "tauri-candidate-$PID.json"
    $tempFiles += $config
    $overlay | ConvertTo-Json -Depth 5 | Set-Content $config -Encoding utf8
    $buildArgs += @('--config', $config)
  } elseif ($env:VIBE_USAGE_BUILD_KIND -eq 'fallback') {
    throw 'The fallback requires a candidate version newer than the installed native version.'
  }
  Invoke-VibeRustPathRemapping -Workspace $buildPaths.Workspace -Build { & pnpm @buildArgs }
  if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
  }

  if ($signingEnabled) {
    $version = if ($CandidateVersion) { $CandidateVersion } else { (Get-Content package.json | ConvertFrom-Json).version }
    $installer = Find-VibeInstaller -BuildPaths $buildPaths -Version $version -ExternalTest:($env:VIBE_USAGE_BUILD_KIND -eq 'external-test')

    $artifactsToVerify = if ($useSignPath) {
      @($installer.FullName)
    } else {
      @((Join-Path $buildPaths.ReleaseDirectory 'vibe-usage-app.exe'), $installer.FullName)
    }

    foreach ($artifact in $artifactsToVerify) {
      $signature = Get-AuthenticodeSignature $artifact
      $signatureStatus = $signature.Status.ToString()
      if ($signatureStatus -eq "NotSigned" -or $signatureStatus -eq "HashMismatch") {
        throw "Invalid Authenticode signature for ${artifact}: $($signature.Status)"
      }
      if ($signatureStatus -ne "Valid") {
        $message = "Untrusted Authenticode signature for ${artifact}: $($signature.Status). $($signature.StatusMessage)"
        if ($allowUntrustedSignature) {
          Write-Warning $message
        } else {
          throw $message
        }
      }
    }
    Write-Host "== Windows code signatures verified =="
  }
} finally {
  foreach ($tempFile in $tempFiles) {
    Remove-Item -LiteralPath $tempFile -Force -ErrorAction SilentlyContinue
  }
}
