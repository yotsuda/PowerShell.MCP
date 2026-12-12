# Build-AllPlatforms.ps1
# Builds PowerShell.MCP.dll and the win-x64 PowerShell.MCP.Proxy.exe on this
# Windows machine and deploys them into the installed module.
#
# Windows only. The proxy is published with Native AOT, which does not compile
# across operating systems, so the linux-x64 / osx-x64 / osx-arm64 proxies are
# built on their own OS by .github/workflows/release.yml (run it by hand with
# workflow_dispatch for a build that publishes nothing). The installed module's
# bin\<other rid> folders are left as they are.

[CmdletBinding(DefaultParameterSetName = 'Target')]
param(
    [Parameter(Position = 0, ParameterSetName = 'Target')]
    [ValidateSet('Dll', 'WinX64')]
    [string[]]$Target,
    # Shortcut for fast iteration on the in-pwsh module: equivalent to
    # -Target Dll (no proxy rebuild for any platform). Useful while
    # iterating on Cmdlets/ or Resources/MCPPollingEngine.ps1 because
    # the proxy.exe stays unchanged and the running MCP session keeps
    # working — only the DLL gets rebuilt and dropped into the module
    # folder.
    [Parameter(ParameterSetName = 'DllOnly')]
    [switch]$DllOnly,
    [string]$Configuration = 'Release',
    [string]$OutputBase,
    [switch]$Sign,
    # Local signing cert for -Sign. Set $env:POWERSHELLMCP_PFX_PATH to your
    # PFX location; kept out of this public repo so the cert's storage path
    # isn't disclosed. Override per-invocation with -PfxPath.
    [string]$PfxPath = $env:POWERSHELLMCP_PFX_PATH,
    [string]$TimestampUrl = 'http://timestamp.digicert.com'
)

# -DllOnly is a sugar shortcut equivalent to -Target Dll. Resolved
# here (before $Target's all-targets default kicks in) so the rest
# of the script just sees a normal $Target list.
if ($DllOnly) {
    $Target = @('Dll')
}

$ErrorActionPreference = 'Stop'

# No process is stopped. Every locked file is replaced by a move-then-copy
# swap (Install-FileWithStash below), which Windows allows on a file that
# is loaded or running: the lock follows the renamed file, and the new one
# lands at the original name.
#  - PowerShell.MCP.dll / Ude.NetStandard.dll are loaded by the
#    MCP-spawned pwsh consoles, which outlive the proxy (they detach and
#    keep running — see MCPPollingEngine's liveness check).
#  - bin\<rid>\PowerShell.MCP.Proxy.exe is image-locked by every running
#    MCP server. Stopping those is not an option: a client may never
#    respawn a server it lost — Claude Code keeps each session process
#    alive in its daemon and does not restart a dead proxy, so a build run
#    from inside a conversation would cut that conversation off for good.
#    Running servers keep the old exe; each new session starts the new one.

# Replaces $Destination with $Source even while $Destination is loaded or
# running: the old file is renamed to <name>.stash-<n> first. Stashes left
# by earlier runs are deleted on the way in once nothing holds them, and
# this run's stash right away when the old file turned out not to be held.
function Install-FileWithStash([string]$Source, [string]$Destination) {
    $dir = Split-Path $Destination -Parent
    $name = Split-Path $Destination -Leaf
    Get-ChildItem -LiteralPath $dir -Filter "$name.stash-*" -ErrorAction SilentlyContinue |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }
    $stash = $null
    if (Test-Path -LiteralPath $Destination) {
        $stash = "$Destination.stash-$(Get-Random)"
        Move-Item -LiteralPath $Destination -Destination $stash -Force
    }
    Copy-Item -LiteralPath $Source -Destination $Destination -Force
    if ($stash -and (Test-Path -LiteralPath $stash)) {
        Remove-Item -LiteralPath $stash -Force -ErrorAction SilentlyContinue
    }
}

# If no target specified, build all
$allTargets = @('Dll', 'WinX64')
if (-not $Target) {
    $Target = $allTargets
}

# Map target names to RIDs
$ridMap = @{
    'WinX64'   = 'win-x64'
}

# Determine output base from the installed module if not specified. A machine
# may have more than one copy on PSModulePath (an AllUsers install under
# Program Files next to a user-writable one such as C:\PSModules, which
# PSModulePath lists later), and the first one found is not necessarily
# one this process can write to: deploying into Program Files without
# elevation fails at the first Move-Item with "Access to the path is
# denied". The first copy whose folder accepts a file is used; the probe
# is a real file create, since ACLs cannot be judged from the path alone.
# PlatyPS\Build-Help.ps1 resolves the installed module the same way.
function Test-DirectoryWritable([string]$Path) {
    $probe = Join-Path $Path ".write-probe-$(Get-Random)"
    try {
        [IO.File]::WriteAllBytes($probe, [byte[]]@())
        Remove-Item -LiteralPath $probe -Force
        return $true
    } catch {
        return $false
    }
}

if (-not $OutputBase) {
    $candidates = @(Get-Module PowerShell.MCP -ListAvailable)
    if (-not $candidates) {
        Write-Error "PowerShell.MCP module not found. Please install the module first or specify -OutputBase parameter."
        exit 1
    }
    $module = $candidates | Where-Object { Test-DirectoryWritable $_.ModuleBase } | Select-Object -First 1
    if (-not $module) {
        $list = ($candidates | ForEach-Object { "  $($_.Version)  $($_.ModuleBase)" }) -join "`n"
        Write-Error "No writable PowerShell.MCP install found (run elevated, or pass -OutputBase). Found:`n$list"
        exit 1
    }
    $OutputBase = $module.ModuleBase
    Write-Host "Detected module path: $OutputBase" -ForegroundColor Gray
    foreach ($other in ($candidates | Where-Object { $_.ModuleBase -ne $module.ModuleBase })) {
        Write-Host "  (not deploying to $($other.Version) at $($other.ModuleBase))" -ForegroundColor DarkGray
    }
}

$moduleProjectPath = Join-Path $PSScriptRoot 'PowerShell.MCP'
$proxyProjectPath = Join-Path $PSScriptRoot 'PowerShell.MCP.Proxy'
$stagingPath = Join-Path $PSScriptRoot 'Staging'

Write-Host "========================================" -ForegroundColor Cyan
Write-Host "PowerShell.MCP Build Script" -ForegroundColor Cyan
Write-Host "Output: $OutputBase" -ForegroundColor Cyan
Write-Host "Target: $($Target -join ', ')" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan
Write-Host ""

# =============================================================================
# Build PowerShell.MCP.dll (if Dll target specified)
# =============================================================================
if ('Dll' -in $Target) {
    Write-Host "[Dll] Building PowerShell.MCP.dll..." -ForegroundColor Yellow

    $buildArgs = @(
        'build'
        $moduleProjectPath
        '-c', $Configuration
        '--no-incremental'
        '--source', 'https://api.nuget.org/v3/index.json'
    )

    & dotnet @buildArgs

    if ($LASTEXITCODE -ne 0) {
        Write-Error "PowerShell.MCP.dll build failed!"
        exit 1
    }

    Write-Host "  Build completed" -ForegroundColor Green

    # Copy required files to OutputBase
    Write-Host "  Copying module files..." -ForegroundColor Gray

    # Source paths (deploy net8.0 — forward compatible with .NET 9)
    $buildOutputPath = Join-Path $moduleProjectPath "bin\$Configuration\net8.0"

    # Both DLLs are held by any open MCP console, so they go through the
    # move-then-copy swap rather than a plain overwrite.
    Install-FileWithStash (Join-Path $buildOutputPath 'PowerShell.MCP.dll') (Join-Path $OutputBase 'PowerShell.MCP.dll')
    # Ude.NetStandard.dll: try build output first, fallback to NuGet cache.
    # The file almost never changes, so it is left alone when identical.
    $udeDll = Join-Path $env:USERPROFILE '.nuget\packages\ude.netstandard\1.2.0\lib\netstandard2.0\Ude.NetStandard.dll'
    $udeBuildPath = Join-Path $buildOutputPath 'Ude.NetStandard.dll'
    $udeSrc = if (Test-Path $udeBuildPath) { $udeBuildPath } elseif (Test-Path $udeDll) { $udeDll } else { $null }
    $udeDst = Join-Path $OutputBase 'Ude.NetStandard.dll'
    if (-not $udeSrc) {
        Write-Warning "  Ude.NetStandard.dll not found!"
    } elseif ((Test-Path $udeDst) -and (Get-FileHash $udeSrc).Hash -eq (Get-FileHash $udeDst).Hash) {
        # Identical: nothing to deploy, and nothing to fight a lock over.
    } else {
        Install-FileWithStash $udeSrc $udeDst
    }
    Write-Host "  Copied: PowerShell.MCP.dll" -ForegroundColor Green
    Write-Host "  Copied: Ude.NetStandard.dll" -ForegroundColor Green

    # Copy manifest, script, and format files from Staging
    Copy-Item (Join-Path $stagingPath 'PowerShell.MCP.psd1') -Destination $OutputBase -Force
    Copy-Item (Join-Path $stagingPath 'PowerShell.MCP.psm1') -Destination $OutputBase -Force
    Copy-Item (Join-Path $stagingPath 'PowerShell.MCP.Format.ps1xml') -Destination $OutputBase -Force
    Write-Host "  Copied: PowerShell.MCP.psd1" -ForegroundColor Green
    Write-Host "  Copied: PowerShell.MCP.psm1" -ForegroundColor Green
    Write-Host "  Copied: PowerShell.MCP.Format.ps1xml" -ForegroundColor Green

    # Copy third-party license notices (LGPL-2.1 obligation for Ude.NetStandard)
    Copy-Item (Join-Path $PSScriptRoot 'THIRD_PARTY_NOTICES.md') -Destination $OutputBase -Force
    $licensesSrc = Join-Path $PSScriptRoot 'licenses'
    $licensesDst = Join-Path $OutputBase 'licenses'
    if (Test-Path $licensesDst) { Remove-Item $licensesDst -Recurse -Force }
    Copy-Item $licensesSrc -Destination $licensesDst -Recurse -Force
    Write-Host "  Copied: THIRD_PARTY_NOTICES.md" -ForegroundColor Green
    Write-Host "  Copied: licenses\" -ForegroundColor Green

    Write-Host ""
}

# =============================================================================
# Build PowerShell.MCP.Proxy (for specified platforms)
# =============================================================================
$proxyTargets = $Target | Where-Object { $_ -ne 'Dll' }

if ($proxyTargets) {
    Write-Host "[Proxy] Building PowerShell.MCP.Proxy..." -ForegroundColor Yellow

    # Running proxies are NOT stopped (see the note at the top): publish
    # goes to a temp folder, and the result is swapped in next to the
    # image-locked exe.
    $binBase = Join-Path $OutputBase 'bin'

    foreach ($t in $proxyTargets) {
        $rid = $ridMap[$t]
        Write-Host "  [$rid] Publishing..." -ForegroundColor Gray

        $outputDir = Join-Path $binBase $rid

        if (-not (Test-Path $outputDir)) {
            New-Item -Path $outputDir -ItemType Directory -Force | Out-Null
        }

        $publishDir = Join-Path ([IO.Path]::GetTempPath()) "PowerShell.MCP.Proxy-publish-$rid-$(Get-Random)"

        $publishArgs = @(
            'publish'
            $proxyProjectPath
            '-c', $Configuration
            '-r', $rid
            '-o', $publishDir
            '--self-contained'
            '--source', 'https://api.nuget.org/v3/index.json'
        )

        & dotnet @publishArgs

        if ($LASTEXITCODE -ne 0) {
            Remove-Item -LiteralPath $publishDir -Recurse -Force -ErrorAction SilentlyContinue
            Write-Error "[$rid] Build failed!"
            exit 1
        }

        # Native AOT publishes the exe plus its native symbols (.pdb); only the
        # exe is shipped.
        $exeName = if ($rid -like 'win-*') { 'PowerShell.MCP.Proxy.exe' } else { 'PowerShell.MCP.Proxy' }
        Install-FileWithStash (Join-Path $publishDir $exeName) (Join-Path $outputDir $exeName)
        Remove-Item -LiteralPath $publishDir -Recurse -Force -ErrorAction SilentlyContinue

        $exePath = Join-Path $outputDir $exeName

        if (Test-Path $exePath) {
            $size = [math]::Round((Get-Item $exePath).Length / 1MB, 2)
            Write-Host "  [$rid] Success ($size MB)" -ForegroundColor Green
        } else {
            Write-Warning "  [$rid] Executable not found at expected path"
        }
    }

    Write-Host ""
}

# =============================================================================
# Authenticode-sign Windows binaries (PowerShell.MCP.dll + Proxy.exe)
# =============================================================================
# WDAC / Device Guard environments block unsigned binaries. Signing with our
# self-signed cert lets IT add the cert as a trusted publisher once instead of
# whitelisting per-version SHA-256 hashes (which break on every update).
# See issue #46.

$signTargets = @()
if ('Dll' -in $Target) {
    $signTargets += Join-Path $OutputBase 'PowerShell.MCP.dll'
}
if ('WinX64' -in $Target) {
    $signTargets += Join-Path $OutputBase 'bin\win-x64\PowerShell.MCP.Proxy.exe'
}

if ($signTargets -and $Sign) {
    Write-Host "[Sign] Authenticode-signing Windows binaries..." -ForegroundColor Yellow

    if (-not $PfxPath -or -not (Test-Path $PfxPath)) {
        Write-Error "  PFX not found. Set `$env:POWERSHELLMCP_PFX_PATH to your signing cert or pass -PfxPath. (got: '$PfxPath')"
        exit 1
    }

    $pfxPassword = Read-Host "  Enter PFX password" -AsSecureString
    $cert = Get-PfxCertificate -FilePath $PfxPath -Password $pfxPassword

    foreach ($file in $signTargets) {
        if (-not (Test-Path $file)) {
            Write-Warning "  Missing: $file — skipping"
            continue
        }
        $result = Set-AuthenticodeSignature `
            -FilePath $file `
            -Certificate $cert `
            -HashAlgorithm SHA256 `
            -TimestampServer $TimestampUrl `
            -IncludeChain NotRoot
        if ($result.Status -eq 'Valid') {
            Write-Host "  Signed: $(Split-Path $file -Leaf)" -ForegroundColor Green
        } else {
            Write-Error "  Sign failed for $file : $($result.StatusMessage)"
            exit 1
        }
    }
    Write-Host ""
} elseif ($signTargets) {
    Write-Host "[Sign] Skipping signing (pass -Sign to enable, e.g. for publish builds)." -ForegroundColor Gray
    Write-Host ""
}

# =============================================================================
# Summary: Verify built files
# =============================================================================
Write-Host "[Summary] Verifying output..." -ForegroundColor Yellow

$expectedFiles = @()

if ('Dll' -in $Target) {
    $expectedFiles += @(
        'PowerShell.MCP.dll',
        'PowerShell.MCP.psd1',
        'PowerShell.MCP.psm1',
        'PowerShell.MCP.Format.ps1xml',
        'Ude.NetStandard.dll',
        'THIRD_PARTY_NOTICES.md',
        'licenses\Ude.NetStandard\COPYING',
        'licenses\Ude.NetStandard\MPL-1.1.txt',
        'licenses\Ude.NetStandard\gpl-2.0.txt',
        'licenses\Ude.NetStandard\lgpl-2.1.txt',
        'en-US\PowerShell.MCP-help.xml'
    )
}

foreach ($t in ($Target | Where-Object { $_ -ne 'Dll' })) {
    $rid = $ridMap[$t]
    $exeName = if ($rid -like 'win-*') { 'PowerShell.MCP.Proxy.exe' } else { 'PowerShell.MCP.Proxy' }
    $expectedFiles += "bin\$rid\$exeName"
}

$allPresent = $true
foreach ($file in $expectedFiles) {
    $path = Join-Path $OutputBase $file
    if (-not (Test-Path $path)) {
        Write-Warning "  Missing: $file"
        $allPresent = $false
    }
}

if ($allPresent -and $expectedFiles.Count -gt 0) {
    Write-Host "  All built files present" -ForegroundColor Green
}

# =============================================================================
# Check for unexpected files in output directory
# =============================================================================
Write-Host "[Cleanup] Checking for unexpected files..." -ForegroundColor Yellow

$allowedFiles = @(
    'PowerShell.MCP.dll',
    'PowerShell.MCP.psd1',
    'PowerShell.MCP.psm1',
    'PowerShell.MCP.Format.ps1xml',
    'Ude.NetStandard.dll',
    'THIRD_PARTY_NOTICES.md'
)

$allowedDirs = @(
    'bin',
    'en-US',
    'licenses'
)

$unexpectedItems = @()
# Old files a running process still holds after Install-FileWithStash.
# Expected while MCP sessions are open; a later run deletes them, and
# RELEASE.md's staging step leaves them out of the package.
$heldStashes = @()

# Check root level files
Get-ChildItem $OutputBase -File | ForEach-Object {
    if ($_.Name -like '*.stash-*') {
        $heldStashes += $_.Name
    } elseif ($_.Name -notin $allowedFiles) {
        $unexpectedItems += $_.Name
    }
}

# Check root level directories
Get-ChildItem $OutputBase -Directory | ForEach-Object {
    if ($_.Name -notin $allowedDirs) {
        $unexpectedItems += "$($_.Name)\"
    }
}

# Check bin directory structure
$binPath = Join-Path $OutputBase 'bin'
if (Test-Path $binPath) {
    $allowedPlatforms = @('win-x64', 'linux-x64', 'osx-x64', 'osx-arm64')

    Get-ChildItem $binPath -Directory | ForEach-Object {
        if ($_.Name -notin $allowedPlatforms) {
            $unexpectedItems += "bin\$($_.Name)\"
        }
    }

    # Check each platform directory
    foreach ($platform in $allowedPlatforms) {
        $platformPath = Join-Path $binPath $platform
        if (Test-Path $platformPath) {
            $expectedExe = if ($platform -like 'win-*') { 'PowerShell.MCP.Proxy.exe' } else { 'PowerShell.MCP.Proxy' }
            Get-ChildItem $platformPath -File | ForEach-Object {
                if ($_.Name -like '*.stash-*') {
                    $heldStashes += "bin\$platform\$($_.Name)"
                } elseif ($_.Name -ne $expectedExe) {
                    $unexpectedItems += "bin\$platform\$($_.Name)"
                }
            }
        }
    }
}

# Check en-US directory
$enUSPath = Join-Path $OutputBase 'en-US'
if (Test-Path $enUSPath) {
    $allowedHelpFiles = @('PowerShell.MCP-help.xml', 'PowerShell.MCP.dll-Help.xml')
    Get-ChildItem $enUSPath -File | ForEach-Object {
        if ($_.Name -notin $allowedHelpFiles) {
            $unexpectedItems += "en-US\$($_.Name)"
        }
    }
}

if ($unexpectedItems.Count -gt 0) {
    Write-Warning "  Unexpected files found in output directory:"
    foreach ($item in $unexpectedItems) {
        Write-Warning "    - $item"
    }
    Write-Host "  Consider removing these before publishing." -ForegroundColor Yellow
} else {
    Write-Host "  No unexpected files found" -ForegroundColor Green
}
if ($heldStashes.Count -gt 0) {
    Write-Host "  Previous versions still in use by running processes (removed on a later run):" -ForegroundColor Gray
    foreach ($item in $heldStashes) {
        Write-Host "    - $item" -ForegroundColor Gray
    }
}
Write-Host ""
Write-Host "========================================" -ForegroundColor Cyan
Write-Host "Build completed successfully!" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan
