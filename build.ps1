<#
    Builds every distribution form of Reclaim and writes SHA-256 checksums.

    Three artifacts, in ascending order of antivirus risk:

      1. framework-dependent exe (~250 KB) - needs the .NET 8 Desktop Runtime.
         Lowest risk: tiny, no bundled runtime, nothing to unpack.
      2. self-contained folder     - no runtime needed, nothing self-extracts at startup.
         The recommended download for most people.
      3. self-contained single file - one .exe that unpacks native libraries to a temp
         directory on first run. Most convenient, and the form heuristic scanners are
         most suspicious of. See docs/ANTIVIRUS.md. Produced twice: as the .exe itself,
         and zipped, because the .exe exceeds GitHub's 100 MB repository file limit.

    Compression is deliberately off everywhere: a compressed bundle looks like a packed
    binary, which is one of the strongest false-positive triggers there is.
#>
[CmdletBinding()]
param(
    [string]$Version = "1.0.0",
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$out = Join-Path $PSScriptRoot "dist"
Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $out | Out-Null

$common = @(
    "-c", $Configuration,
    "-r", "win-x64",
    "-p:Version=$Version",
    "--nologo"
)

Write-Host "==> framework-dependent (needs .NET 8 Desktop Runtime)" -ForegroundColor Cyan
dotnet publish @common --self-contained false -p:PublishSingleFile=true `
    -o "$out\fd" | Out-Null
Copy-Item "$out\fd\Reclaim.exe" "$out\Reclaim-$Version-win-x64-framework-dependent.exe"
Remove-Item "$out\fd" -Recurse -Force

Write-Host "==> self-contained folder (recommended)" -ForegroundColor Cyan
$folder = "$out\Reclaim-$Version-win-x64"
dotnet publish @common --self-contained true -p:PublishSingleFile=false `
    -o $folder | Out-Null
Get-ChildItem $folder -Include *.pdb -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue
Compress-Archive -Path "$folder\*" -DestinationPath "$folder.zip" -Force
Remove-Item $folder -Recurse -Force

Write-Host "==> self-contained single file" -ForegroundColor Cyan
$single = "$out\Reclaim-$Version-win-x64-single-file.exe"
dotnet publish @common --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=false `
    -o "$out\sf" | Out-Null
Copy-Item "$out\sf\Reclaim.exe" $single
Remove-Item "$out\sf" -Recurse -Force

# The single file exe is ~154 MB and GitHub refuses repository files over 100 MB, so it is
# also published zipped (~62 MB) and only the zip is committed. The exe stays in dist/ for
# local use and for the release upload, where the limit is 2 GB; .gitignore keeps it out of
# the repository so a push can never fail on its size.
Write-Host "==> single file, zipped for GitHub (100 MB repository limit)" -ForegroundColor Cyan
Compress-Archive -Path $single -DestinationPath "$out\Reclaim-$Version-win-x64-single-file.zip" -Force

Write-Host "`n==> checksums" -ForegroundColor Cyan
$lines = Get-ChildItem $out -File | Sort-Object Name | ForEach-Object {
    $h = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower()
    "$h  $($_.Name)"
}
$lines | Set-Content "$out\SHA256SUMS.txt" -Encoding ascii
$lines | ForEach-Object { Write-Host "   $_" }

Write-Host "`nArtifacts in $out" -ForegroundColor Green
Get-ChildItem $out -File | Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,2)}} | Format-Table -AutoSize
