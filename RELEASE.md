# Release Guide

This document describes how to cut a release of **PowerShell.MCP** and publish it to the [PowerShell Gallery](https://www.powershellgallery.com/packages/PowerShell.MCP).

> **Audience**: repo maintainers with PSGallery co-owner rights.
> Secrets (API keys, signing certificate password, vault paths) are **never** stored in this repo. They live only in GitHub Actions repo secrets and in the maintainer's local environment.

---

## Overview

A release of PowerShell.MCP consists of:

1. Version bump across **three** files (manifest + two `.csproj`)
2. New section added to `CHANGELOG.md`
3. Pre-flight local build / test
4. Commit + push to `main`
5. Tag `vX.Y.Z` + push tag → GitHub Actions handles everything downstream

The GitHub Actions workflow at `.github/workflows/release.yml` handles: version-consistency + syntax/IEX checks, CHANGELOG-section fail-fast, **the full unit suite (net8.0 + net9.0)**, multi-RID build, PlatyPS help XML generation, Authenticode signing (DLL + `win-x64` Proxy.exe only), signing-distribution assertion, **an Import-Module smoke test of the assembled artifact**, PSGallery publish, and GitHub Release creation from `CHANGELOG.md`.

### Release gates (what blocks an irreversible publish)

PSGallery publishes cannot be deleted or replaced — only unlisted. The workflow therefore re-proves the release on the runner instead of trusting the maintainer's local run; every gate below runs *before* `Publish to PSGallery`, and any failure aborts the release with nothing published:

1. **Version consistency** — psd1 ModuleVersion and both `.csproj` `<Version>` must equal the tag.
2. **PowerShell syntax + AMSI #50 IEX guard** — first-party `.ps1`/`.psm1` parse; the polling engine stays free of `Invoke-Expression`.
3. **CHANGELOG section (fail fast)** — release notes for the tagged version must exist (extracted up front, so a forgotten section fails in seconds — not after publish).
4. **Unit suite (net8.0 + net9.0)** — `dotnet test` on the exact tagged commit; CI never relies on the local `Run-AllTests.ps1` having been run.
5. **Signing distribution** — the right files signed, script files left unsigned.
6. **Assembled-module smoke test** — the staged, signed package is imported and must report the tagged version, expose its command surface (incl. `Restart-MCPServer`), and resolve its bundled proxy.

Manual fallback is documented at the bottom but should rarely be needed.

---

## Prerequisites

Each maintainer who can publish needs:

- **GitHub permissions**: Write or Admin on this repo
- **PSGallery account** listed as a co-owner of the `PowerShell.MCP` package
  - Request via the [Manage Owners](https://www.powershellgallery.com/packages/PowerShell.MCP/Manage) page
  - Each owner generates their own API key at [PSGallery API Keys](https://www.powershellgallery.com/account/apikeys)
- **Code signing certificate** (yotsuda's) — required, not optional
  - Rationale: WDAC / Device Guard environments block unsigned native binaries. See [issue #46](https://github.com/yotsuda/PowerShell.MCP/issues/46).
  - The workflow signs through Azure Key Vault (`kv-yotsuda-sign`, certificate `yotsuda`): the key never leaves it, and the runner never holds it (see [GitHub Actions secrets](#github-actions-secrets))
- Local toolchain:
  - PowerShell 7.4+
  - .NET SDK 8.0 and 9.0 (both — main DLL is net8.0, Proxy is net9.0)
  - Git
  - `gh` CLI (for tag push and release verification)

---

## Versioning

PowerShell.MCP follows [Semantic Versioning](https://semver.org/):

- **MAJOR** — breaking changes to cmdlet parameters, MCP tool contracts, or proxy protocol
- **MINOR** — new cmdlets, new MCP tools, new parameters (backward-compatible)
- **PATCH** — bug fixes, documentation, performance

The current version lives in **three** files that must be kept in sync. The release workflow's `Verify version consistency` step fails fast if they disagree.

| File | Format | Example |
| --- | --- | --- |
| `Staging/PowerShell.MCP.psd1` | 3-part | `ModuleVersion = '1.7.8'` |
| `PowerShell.MCP/PowerShell.MCP.csproj` | 4-part | `<Version>1.7.8.0</Version>` |
| `PowerShell.MCP.Proxy/PowerShell.MCP.Proxy.csproj` | 4-part | `<Version>1.7.8.0</Version>` |

---

## Release procedure

### 1. Bump version (three files)

Edit all three files to the same logical version (`1.7.8` / `1.7.8.0`):

```powershell
# Manual edits to:
#   Staging/PowerShell.MCP.psd1              — ModuleVersion = '1.7.8'
#   PowerShell.MCP/PowerShell.MCP.csproj     — <Version>1.7.8.0</Version>
#   PowerShell.MCP.Proxy/PowerShell.MCP.Proxy.csproj — <Version>1.7.8.0</Version>
```

### 2. Add a release-notes section

Prepend a new `# Version: X.Y.Z` section to `CHANGELOG.md`:

```markdown
# Version: 1.7.8
## New Features
- ...

## Improvements
- ...

## Bug Fixes
- ...


# Version: 1.7.7
... (previous sections kept for history) ...
```

The workflow extracts the section matching the pushed tag; tagging without a matching section fails the workflow before publish (this is intentional).

### 3. Local build smoke test

Verify the module builds cleanly and loads on the dev machine:

```powershell
.\Build-AllPlatforms.ps1              # Builds the DLL + win-x64 proxy, writes to installed module path
Import-Module PowerShell.MCP -Force
Get-Module PowerShell.MCP             # Should show the new version
Get-Command -Module PowerShell.MCP    # All expected cmdlets present
```

Run the test suite:

```powershell
.\Tests\Run-AllTests.ps1
```

The proxy is published with Native AOT, which does not compile across operating systems, so a local build makes the Windows proxy only. To build all four the way the release does — each on its own OS, with the AOT, glibc and start-up checks — run the `Release` workflow by hand (Actions → Release → Run workflow, or `gh workflow run release.yml --ref main`). Run by hand it publishes nothing and uploads the staged module as an artifact; use it to get the Linux and macOS binaries for the second-machine test below.

Then run the manual procedure in [docs/Pre-Release-Test-Procedure.md](docs/Pre-Release-Test-Procedure.md) on a **second machine** with this build installed: it covers what the unit suite cannot — the tool list the client receives, consoles that outlive a conversation, the idle close, and remote control against a real second machine.

Optional (but recommended for signed releases): verify local signing still works end-to-end:

```powershell
.\Build-AllPlatforms.ps1 -Sign        # Prompts once for PFX password
```

The `-Sign` path is only needed to test the local signing flow. The **actual signing used by the release happens in CI** from the GHA secrets — the local signed copy is never published.

### 4. Commit and push to main

```powershell
git add Staging/PowerShell.MCP.psd1 `
        PowerShell.MCP/PowerShell.MCP.csproj `
        PowerShell.MCP.Proxy/PowerShell.MCP.Proxy.csproj `
        CHANGELOG.md
git commit -m "Bump version to 1.7.8"
git push origin main
```

(Use separate commits for actual code changes that comprise the release; the version-bump + release-notes commit goes last.)

### 5. Tag and push — this triggers the release

```powershell
git tag v1.7.8
git push origin v1.7.8
```

That tag push starts `release.yml`, which:

1. Verifies all 3 version sources match `v1.7.8`
2. Syntax-checks the PowerShell sources and enforces the AMSI #50 IEX guard
3. Extracts the matching `CHANGELOG.md` section **up front** — a missing section fails here, before any build or publish
4. Runs the **full unit suite** (`dotnet test`, net8.0 + net9.0) — a red test aborts the release
5. Builds DLL (net8.0) + Proxy for all 4 RIDs with Native AOT, each on its own OS in a separate `proxy` job: `win-x64` on Windows, `linux-x64` in Microsoft's .NET 10 cross-build image against its Ubuntu 18.04 sysroot (the job fails if the binary needs a glibc newer than 2.27), `osx-arm64` and `osx-x64` on macOS; each must be an AOT build and answer `initialize`
6. Generates Get-Help XML via PlatyPS
7. Assembles the module directory (DLL, psd1, psm1, Ude.NetStandard.dll, bin/\*/Proxy, en-US/\*.xml, licenses/\*, THIRD_PARTY_NOTICES.md)
8. **Signs exactly two files**: `PowerShell.MCP.dll` + `bin/win-x64/PowerShell.MCP.Proxy.exe` with timestamp from DigiCert
9. Asserts the signing distribution is correct (signed files signed, unsigned files unsigned) — fails publish if not
10. **Smoke-tests the assembled package**: imports it, checks the version equals the tag, the command surface is present, and the bundled proxy resolves — the last gate before publish
11. Publishes to PSGallery
12. Creates a GitHub Release with the `CHANGELOG.md` body extracted in step 3

Total runtime: ~4–6 minutes.

### 6. Post-release verification

```powershell
# PSGallery side
Find-Module PowerShell.MCP -RequiredVersion 1.7.8

# Signature distribution (Save-Module pulls the published copy — does NOT install)
$tmp = Join-Path $env:TEMP "verify-$(Get-Random)"
New-Item -ItemType Directory -Path $tmp -Force | Out-Null   # Save-Module requires an existing directory
Save-Module PowerShell.MCP -RequiredVersion 1.7.8 -Path $tmp
$base = Join-Path $tmp 'PowerShell.MCP\1.7.8'
Get-ChildItem $base -Recurse -File |
    Where-Object { $_.Name -match '\.(dll|exe|psd1|psm1)$' } |
    ForEach-Object {
        $s = Get-AuthenticodeSignature $_.FullName
        [pscustomobject]@{
            File      = $_.Name
            Status    = $s.Status
            Signer    = $s.SignerCertificate.Thumbprint
            Timestamp = [bool]$s.TimeStamperCertificate
        }
    } | Format-Table -AutoSize
```

Expected:

- `PowerShell.MCP.dll` — `Valid`, timestamped
- `bin/win-x64/PowerShell.MCP.Proxy.exe` — `Valid`, timestamped
- `psd1` / `psm1` / `Ude.NetStandard.dll` — `NotSigned`
- Non-Windows Proxy binaries — `UnknownError` (Authenticode is Windows-only; this is expected and not a bug)

---

## Signing rules

These are **load-bearing** rules. The release workflow's `Assert signing distribution` step enforces them; violating them fails the release.

**Sign**:

- `PowerShell.MCP.dll`
- `bin/win-x64/PowerShell.MCP.Proxy.exe`

**Do NOT sign**:

- `PowerShell.MCP.psd1` — `Install-Module` verifies Authenticode signatures on script files and rejects self-signed ones on any machine where the cert is not pre-trusted. Signing the psd1 with a self-signed cert bricks `Install-Module` for most users. (Learned the hard way on UiPathOrch 0.9.16.5.)
- `PowerShell.MCP.psm1` — same reason
- `Ude.NetStandard.dll` — third-party binary, we do not re-sign vendor code
- `bin/linux-x64/PowerShell.MCP.Proxy`, `bin/osx-x64/PowerShell.MCP.Proxy`, `bin/osx-arm64/PowerShell.MCP.Proxy` — Authenticode is a Windows-only signature format; ELF and Mach-O binaries cannot carry it

### Why self-signed is acceptable

PowerShell.MCP uses a self-signed code-signing certificate (`yotsuda.pfx`). The public key is published at <https://github.com/yotsuda/code-signing>. Users in WDAC environments add it as a trusted publisher once, after which every future release passes policy without per-version hash exceptions. A commercial CA cert would remove the one-time trust step but costs hundreds of USD/year; the tradeoff is documented in [issue #46](https://github.com/yotsuda/PowerShell.MCP/issues/46).

### Timestamp

All signatures include a timestamp from `http://timestamp.digicert.com`. This means signatures remain verifiable after the signing cert itself expires, because the timestamp proves the signature existed while the cert was still valid.

---

## GitHub Actions secrets

The `release` job runs in the environment `release` (Settings → Environments), which only a `v*` tag or `main` (the dry run) may use. Signing logs in to Azure from there by OIDC, as the app `gha-PowerShell.MCP-signing` (Key Vault Certificate User and Key Vault Crypto User on `kv-yotsuda-sign`; its federated credentials name this repository's environment `release`), asks Key Vault to sign, and logs out. No signing key or password is stored on GitHub (until 2026-12-12 a PFX and its password were: `CODE_SIGNING_PFX_BASE64`, `CODE_SIGNING_PFX_PASSWORD`, now deleted).

| Where | Name | Purpose |
| --- | --- | --- |
| Repository secret | `PSGALLERY_API_KEY` | API key with `Push` scope for the `PowerShell.MCP` package |
| Environment `release` secret | `AZURE_CLIENT_ID` | The app `gha-PowerShell.MCP-signing` |
| Environment `release` secret | `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID` | Where Key Vault is |
| Repository variable | `KEY_VAULT_URL` | `https://kv-yotsuda-sign.vault.azure.net` |
| Repository variable | `SIGNING_CERT_NAME` | `yotsuda` |

The PSGallery key, on rotation:

```powershell
gh secret set PSGALLERY_API_KEY --repo yotsuda/PowerShell.MCP   # interactive, hidden input from gh
```

If the Azure login or the signing fails, the sign step throws before anything is published, and a signature not by the `yotsuda` certificate (thumbprint `74E5208228DFB12A067747D536BF497B6E98C73C`) is refused.

---

## Optional hardening: require a human approval before publish

The CI gates above are *automated* — they prove correctness but still publish the instant a `v*` tag is pushed. As the install base grows, a recommended extra gate is a **manual approval** so a person confirms intent right before the irreversible PSGallery push. This is a one-time repo-settings change (no workflow rewrite needed):

1. **Settings → Environments → `release`** (it is there: the signing uses it).
2. Add yourself (and any co-maintainers) under **Required reviewers**.
3. Move `PSGALLERY_API_KEY` from repo secrets into the `release` environment's secrets.

With this, every tag push **pauses for a reviewer to approve** before the release job starts (its gates, the signing and the publish all run in that job). Approve from the Actions run page; reject to abort with nothing published. Until this is configured, releases publish automatically once the tag's gates go green.

---

## Rollback

PSGallery does not allow deleting or overwriting a published version. If a release is broken:

1. Publish a patch version (`X.Y.Z+1`) with the fix via the normal release procedure
2. In the PSGallery UI, **unlist** the broken version (Manage Package → Unlist)
   - Unlisted versions remain installable by exact version but are hidden from `Find-Module`
3. Update `CHANGELOG.md` to note the pulled version

Never force-push a release tag — create a new tag instead.

---

## Manual publish (emergency fallback)

Use only if the GHA workflow is broken and a release cannot wait.

A local build makes only the Windows proxy, so take all four from a hand-run `Release` workflow (it publishes nothing and uploads the staged module, signed when the secret is set). Download that artifact and publish it:

```powershell
$ver = '1.7.8'

# The staged module from a hand-run Release workflow (workflow_dispatch).
# Publish-Module wants the folder named after the module.
$stage = Join-Path $env:TEMP 'PowerShell.MCP-publish\PowerShell.MCP'
Remove-Item (Split-Path $stage) -Recurse -Force -ErrorAction SilentlyContinue
gh run download <run-id> --name "PowerShell.MCP-$ver-dry-run" --dir $stage

# Verify signatures on the staged copy
Get-ChildItem $stage -Recurse -File |
    Where-Object { $_.Name -in @('PowerShell.MCP.dll','PowerShell.MCP.Proxy.exe') } |
    Get-AuthenticodeSignature | Format-Table Status, Path

# Publish — use your own PSGallery API key
Publish-Module -Path $stage -NuGetApiKey <your-api-key>

# Create the GitHub Release with ONLY this version's section (mirrors release.yml's
# extraction — do NOT pass the whole CHANGELOG.md, that dumps every past version).
$inSection = $false
$section = foreach ($line in Get-Content CHANGELOG.md) {
    if ($line -match '^# Version:\s*(\S+)') {
        if ($matches[1] -eq $ver) { $inSection = $true; continue }
        elseif ($inSection) { break }
    }
    if ($inSection) { $line }
}
$notes = ($section -join "`n").Trim()
if (-not $notes) { throw "No CHANGELOG.md section found for $ver" }
$notesFile = Join-Path $env:TEMP "release-notes-$ver.md"
Set-Content -Path $notesFile -Value $notes -Encoding UTF8
gh release create "v$ver" --title "v$ver" --notes-file $notesFile
```

Prefer fixing the workflow over using this path — manual publishes bypass the signing-distribution assertion and are easier to get wrong (e.g., leaving signed script files that would break `Install-Module` on user machines).

---

## Checklist (quick reference)

- [ ] Version bumped in all 3 files (psd1 / 2 csproj) to matching value
- [ ] `CHANGELOG.md` has a new `# Version: X.Y.Z` section at the top
- [ ] `.\Build-AllPlatforms.ps1` clean
- [ ] `Release` workflow run by hand (dry run) green — the four Native AOT proxies build and start
- [ ] `.\Tests\Run-AllTests.ps1` green
- [ ] `docs/Pre-Release-Test-Procedure.md` passed on a second machine
- [ ] Bump commit pushed to `main`
- [ ] Tag `vX.Y.Z` pushed
- [ ] GHA `Release` workflow succeeded
- [ ] `Find-Module PowerShell.MCP -RequiredVersion X.Y.Z` returns the new version
- [ ] `Save-Module` verification shows `PowerShell.MCP.dll` + `win-x64/Proxy.exe` signed, nothing else
- [ ] GitHub Release page shows the notes extracted from `CHANGELOG.md`
