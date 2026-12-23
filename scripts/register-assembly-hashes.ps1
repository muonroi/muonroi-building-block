#requires -Version 7.0
<#
.SYNOPSIS
  Registers the SHA-256 of every Muonroi.* assembly shipped in the packed .nupkg files with the
  license server's assembly whitelist (POST /api/v1/assembly-whitelist/approve).

.DESCRIPTION
  Paid-tier activations must send an assembly manifest, and the license server only signs a proof for
  assemblies it has approved (AssemblyWhitelistService). Clients then fail closed in
  CodeIntegrityVerifier when the proof has no approved manifest. This script is the release step that
  keeps the whitelist in sync with what is published, so genuine customers can activate.

  The hash and version are computed exactly like Muonroi.Governance's AssemblyHashCollector:
    - Sha256Hash     = Base64(SHA256(file bytes))
    - Version        = AssemblyInformationalVersion (the file's ProductVersion), else AssemblyVersion
    - PublicKeyToken = lower-case hex, or null for unsigned assemblies

.PARAMETER PackagesDir
  Directory containing the .nupkg files (e.g. ./artifacts/all).

.PARAMETER LicenseServerUrl
  Base URL of the license server, e.g. https://license.truyentm.xyz:8081.

.PARAMETER AdminApiKey
  Admin/CI API key with the license-generate permission. Defaults to $env:LICENSE_SERVER_ADMIN_KEY.

.PARAMETER Source
  Free-text provenance stored with each approval (e.g. the release tag).

.PARAMETER DryRun
  Print the manifest without calling the server.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PackagesDir,
    [string] $LicenseServerUrl = $env:LICENSE_SERVER_URL,
    [string] $AdminApiKey = $env:LICENSE_SERVER_ADMIN_KEY,
    [string] $Source = "publish",
    [switch] $DryRun
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

if (-not (Test-Path $PackagesDir)) {
    throw "[register-assembly-hashes] Packages directory '$PackagesDir' does not exist."
}

if (-not $DryRun) {
    if ([string]::IsNullOrWhiteSpace($LicenseServerUrl)) { throw "[register-assembly-hashes] LicenseServerUrl is required (or set LICENSE_SERVER_URL)." }
    if ([string]::IsNullOrWhiteSpace($AdminApiKey)) { throw "[register-assembly-hashes] AdminApiKey is required (or set LICENSE_SERVER_ADMIN_KEY)." }
}

$workDir = Join-Path ([System.IO.Path]::GetTempPath()) "muonroi-hashes-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $workDir | Out-Null

try {
    $entries = [System.Collections.Generic.Dictionary[string, object]]::new()

    foreach ($nupkg in Get-ChildItem -Path $PackagesDir -Filter '*.nupkg' -File) {
        $zip = [System.IO.Compression.ZipFile]::OpenRead($nupkg.FullName)
        try {
            $dlls = $zip.Entries | Where-Object { $_.FullName -match '^lib/[^/]+/Muonroi\.[^/]+\.dll$' }
            foreach ($dll in $dlls) {
                $target = Join-Path $workDir ([Guid]::NewGuid().ToString('N') + '.dll')
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($dll, $target)

                $bytes = [System.IO.File]::ReadAllBytes($target)
                $hash = [Convert]::ToBase64String([System.Security.Cryptography.SHA256]::HashData($bytes))
                $name = [System.Reflection.AssemblyName]::GetAssemblyName($target)
                $productVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($target).ProductVersion
                $version = if ([string]::IsNullOrWhiteSpace($productVersion)) { $name.Version.ToString() } else { $productVersion }
                $tokenBytes = $name.GetPublicKeyToken()
                $token = if ($tokenBytes -and $tokenBytes.Length -gt 0) { [Convert]::ToHexString($tokenBytes).ToLowerInvariant() } else { $null }

                $key = "$($name.Name)|$version|$hash"
                if (-not $entries.ContainsKey($key)) {
                    $entries[$key] = [ordered]@{
                        assemblyName   = $name.Name
                        version        = $version
                        sha256Hash     = $hash
                        publicKeyToken = $token
                        approvalScope  = 'Global'
                        source         = "$Source ($($nupkg.Name))"
                    }
                }
            }
        }
        finally {
            $zip.Dispose()
        }
    }

    if ($entries.Count -eq 0) {
        throw "[register-assembly-hashes] No Muonroi.* assemblies found in '$PackagesDir'."
    }

    Write-Host "[register-assembly-hashes] $($entries.Count) assembly hash(es) to register."
    $failed = 0
    foreach ($entry in $entries.Values) {
        $label = "$($entry.assemblyName)@$($entry.version)"
        if ($DryRun) {
            Write-Host "  [dry-run] $label $($entry.sha256Hash)"
            continue
        }

        try {
            Invoke-RestMethod -Method Post `
                -Uri "$($LicenseServerUrl.TrimEnd('/'))/api/v1/assembly-whitelist/approve" `
                -Headers @{ 'X-Admin-Api-Key' = $AdminApiKey } `
                -ContentType 'application/json' `
                -Body ($entry | ConvertTo-Json -Compress) | Out-Null
            Write-Host "  approved $label"
        }
        catch {
            $failed++
            $status = $_.Exception.Response.StatusCode.value__
            Write-Error "[register-assembly-hashes] approve failed for ${label}: HTTP $status $($_.ErrorDetails.Message ?? $_.Exception.Message)" -ErrorAction Continue
        }
    }

    if ($failed -gt 0) {
        throw "[register-assembly-hashes] $failed approval(s) failed."
    }
}
finally {
    Remove-Item -Recurse -Force $workDir
}
