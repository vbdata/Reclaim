# Antivirus and SmartScreen

A tool like this is close to worst case for heuristic scanners. It opens a raw volume
handle (`\\.\C:`), enumerates the whole filesystem, and deletes files in bulk. That is a
genuinely accurate description of both a disk cleaner and a wiper, and a scanner cannot tell
them apart from behaviour alone.

Expect false positives until the binary is signed and has reputation. Nothing below is a
trick to evade detection — the goal is to be *identifiable*, which is what actually resolves
these reports.

---

## What triggers a flag

| Trigger | Present here | Notes |
|---|---|---|
| Raw volume access | Yes, unavoidable | It is the whole point of the fast scanner. |
| Bulk file deletion | Yes, unavoidable | Goes through the shell API, which helps a little. |
| Unsigned executable | **Fixable** | The single biggest factor. |
| No version metadata, no icon | Fixed | Blank metadata scores badly; see below. |
| Compressed / packed bundle | Avoided | `EnableCompressionInSingleFile` makes a .NET bundle look packed. Off. |
| Unpacks to `%TEMP%` and runs | Avoided in the folder build | Single-file .NET extracts native libraries at startup — classic dropper shape. |
| No download reputation | Time + signing | SmartScreen scores per-certificate and per-file. |

## What this repository already does

- **Version resources are filled in.** `AssemblyTitle`, `Product`, `Company`, `Copyright`,
  `FileVersion` all populate the Win32 version block. An unsigned binary that refuses to say
  what it is scores considerably worse than one that does.
- **An application icon is embedded.** Icon-less executables are statistically suspicious.
- **No compression, no obfuscation, no packing.** `PublishReadyToRun` is used instead —
  faster startup, and it does not resemble a packer.
- **The manifest requests `asInvoker`,** not `requireAdministrator`. Demanding elevation up
  front is both bad manners and a heuristic signal.
- **Three build shapes** (`build.ps1`), so anyone hitting a false positive can drop to a form
  with less surface:

  | Artifact | Size | AV risk |
  |---|---|---|
  | `...-framework-dependent.exe` | ~0.4 MB | Lowest — needs the .NET 8 Desktop Runtime |
  | `...-win-x64.zip` (folder build) | ~61 MB | Low — self-contained, nothing self-extracts |
  | `...-single-file.exe` | ~154 MB | Highest — unpacks native libs to `%TEMP%` at startup |

- **`SHA256SUMS.txt` ships with every release** so a download can be verified.

## What still needs doing — in order of effect

### 1. Sign the binary

This is the fix. Everything else is marginal by comparison.

- **[Azure Trusted Signing](https://learn.microsoft.com/azure/trusted-signing/)** — around
  $10/month, no hardware token, integrates with GitHub Actions. Eligibility rules apply
  (organisations generally need a verifiable trading history; there is an individual tier).
  Verify current pricing and eligibility before committing — both have changed more than once.
- **OV certificate** from a CA — a few hundred euro a year. SmartScreen reputation then
  accrues gradually across downloads.
- **EV certificate** — more expensive, hardware token or cloud HSM, but grants SmartScreen
  reputation more or less immediately.

For a company like a consultancy, Azure Trusted Signing is usually the best value. Sign in CI
so the key never sits on a workstation.

### 2. Publish build provenance

`.github/workflows/release.yml` attests every release artifact with
`actions/attest-build-provenance`. That produces a signed, verifiable statement that this
exact binary was produced by this exact public source on GitHub's runners. It does not stop a
scanner, but it lets anyone — including a vendor analyst — confirm the binary is not tampered
with:

```bash
gh attestation verify Reclaim-1.0.0-win-x64-single-file.exe --repo OWNER/reclaim
```

### 3. Submit false positives

Vendors fix these quickly when asked, and the fix is global.

- **Microsoft Defender** — submit at
  <https://www.microsoft.com/en-us/wdsi/filesubmission> as *Software developer* →
  *Incorrectly detected*. Turnaround is usually a day or two.
- **Everyone else** — upload to [VirusTotal](https://www.virustotal.com), then use each
  flagging vendor's false-positive form. Most publish one; VirusTotal links to many.
- Re-submit after every release: detections are per-hash, so a new build starts over until
  the certificate has reputation.

### 4. Give SmartScreen something to chew on

Reputation builds from downloads of a consistently-signed binary. Keep the same certificate
across releases, publish through GitHub Releases rather than moving download URLs around, and
do not rename the executable between versions.

---

## For users seeing a warning

1. Check the hash against `SHA256SUMS.txt`:
   ```powershell
   Get-FileHash .\Reclaim-1.0.0-win-x64-single-file.exe -Algorithm SHA256
   ```
2. Upload it to VirusTotal. A handful of heuristic hits on an unsigned tool that reads raw
   disks is expected; a broad consensus of named-malware detections is not — if you see that,
   do not run it and please open an issue.
3. Prefer the **folder build** or the **framework-dependent build**, which trip fewer scanners.
4. Or build it yourself — it is one command and there are no third-party dependencies:
   ```bash
   dotnet publish -c Release -r win-x64 --self-contained true -o publish
   ```

The source is small on purpose. The scanner is about 700 lines across
`Scan/MftScanner.cs` and `Scan/WalkScanner.cs`; deletion is one file,
`Native/ShellDelete.cs`, and it calls `SHFileOperation` with `FOF_ALLOWUNDO`. It is
genuinely reviewable in an afternoon.
