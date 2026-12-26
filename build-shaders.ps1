<#
.SYNOPSIS
  Rebuild SCANsat's Unity asset bundles headlessly - chiefly scan_shaders.scan, which ships in
  GameData\SCANsat\Resources.

.DESCRIPTION
  Runs the Unity editor (2019.4.x, the version ProjectSettings/ProjectVersion.txt pins) in batch mode
  against Bundler.BuildAllAssetBundles (Unity/SCANsat/Assets/Editor/Bundler.cs), waits for it to exit,
  checks its log for shader / script errors, and with -Deploy copies every rebuilt .scan bundle into
  GameData\SCANsat\Resources.

  Place this next to build-release.ps1 at the repo root; paths default relative to it.

  Pitfalls learned the hard way:
   * Unity must be ACTIVATED before batch mode works. An unactivated install fails with
     "Missing or bad username or password" even though a Personal entitlement exists - sign in once
     through Unity Hub (or launch the editor GUI) and re-run.
   * The bundler's output folder AssetBundles/ is gitignored; BuildPipeline throws
     ArgumentException ("The output path 'AssetBundles' doesn't exist") on a fresh checkout unless it
     exists, so this script creates it first.
   * -projectPath / -logFile must travel as ONE pre-quoted argument string: Start-Process does not add
     quotes around array elements containing spaces, and Unity then exits instantly with no log.
   * Linux/macOS shader variants are built only when the editor has those build-support modules;
     otherwise the bundler warns and skips them (SCAN_UI_Loader falls back to the Windows bundle).
   * Close any open Unity instance of this project first - batch mode refuses a second one.

.NOTES
  build-release.ps1 packages GameData from `git archive HEAD`, so COMMIT the rebuilt bundles before it
  will carry them into Releases\*.zip. This script only rebuilds and (optionally) deploys locally.

.EXAMPLE
  .\build-shaders.ps1 -Deploy
#>
[CmdletBinding()]
param(
    [string]$UnityExe     = 'C:\Program Files\Unity\Editor\Unity.exe',
    # NOTE: under Windows PowerShell 5.1 an advanced function's ([CmdletBinding()]) param defaults are
    # bound before $PSScriptRoot exists, so Join-Path there throws on an empty string (pwsh 7 does not).
    # These two therefore default to '' and are resolved in the body below; pass them explicitly to override.
    [string]$ProjectPath  = '',
    [string]$LogPath      = '',
    [int]   $TimeoutMinutes = 20,
    [switch]$Deploy          # copy the rebuilt .scan bundles into GameData\SCANsat\Resources
)

$ErrorActionPreference = 'Stop'

if (-not $ProjectPath) { $ProjectPath = Join-Path $PSScriptRoot 'Unity\SCANsat' }
if (-not $LogPath)     { $LogPath     = Join-Path $env:TEMP 'scansat-unity.log' }

if (-not (Test-Path $UnityExe))              { throw "Unity editor not found: $UnityExe" }
if (-not (Test-Path $ProjectPath))           { throw "Unity project not found: $ProjectPath" }
$resDir = Join-Path $PSScriptRoot 'GameData\SCANsat\Resources'

$running = Get-Process Unity -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Resolve-Path $UnityExe).Path }
if ($running) { throw "Unity is already running from $UnityExe - close it and re-run." }

# 1) The bundler's output folder must exist before BuildAssetBundles runs (gitignored; Unity throws without it).
$outDir = Join-Path $ProjectPath 'AssetBundles'
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }

# 2) Launch headless. One pre-quoted argument string, forward slashes in the project path.
if (Test-Path $LogPath) { Remove-Item $LogPath -Force }
$argLine = '-batchmode -quit -executeMethod Bundler.BuildAllAssetBundles' +
           (' -projectPath "{0}"' -f ($ProjectPath -replace '\\', '/')) +
           (' -logFile "{0}"'     -f $LogPath)

Write-Host "==> Unity:    $UnityExe"
Write-Host "==> Project:  $ProjectPath"
Write-Host "==> Log:      $LogPath"
$proc = Start-Process -FilePath $UnityExe -ArgumentList $argLine -PassThru
Write-Host ("==> Launched PID {0}" -f $proc.Id)

# 3) Wait for the exit (first run imports the whole project; later runs take a minute or two).
if (-not $proc.WaitForExit($TimeoutMinutes * 60 * 1000)) {
    $proc.Kill()
    throw "Unity did not exit within $TimeoutMinutes minutes - killed it. See $LogPath"
}
Write-Host ("==> Unity exited with code {0}" -f $proc.ExitCode)

# 4) Verify the log: no shader/script errors, and a clean batchmode exit.
if (-not (Test-Path $LogPath)) { throw "Unity produced no log at $LogPath" }

$errors = Select-String -Path $LogPath -Pattern 'Shader error|error CS|threw exception' | ForEach-Object { $_.Line.Trim() }
if ($errors) {
    $errors | ForEach-Object { Write-Host "  ERROR: $_" }
    throw "Unity reported errors; see $LogPath"
}
if (-not (Select-String -Path $LogPath -Pattern 'Exiting batchmode successfully' -Quiet)) {
    throw "Unity did not report a clean exit; see the tail of $LogPath"
}

# 5) Report what was built.
Write-Host "==> Bundles in $outDir :"
Get-ChildItem $outDir -Filter '*.scan' | ForEach-Object {
    Write-Host ("    {0,-28} {1,9:N0} bytes   {2}" -f $_.Name, $_.Length, $_.LastWriteTime)
}

# 6) Optional deploy into GameData, proven by hash comparison.
if ($Deploy) {
    if (-not (Test-Path $resDir)) { throw "GameData Resources folder not found: $resDir" }
    Write-Host "==> Deploying to $resDir :"
    foreach ($bundle in Get-ChildItem $outDir -Filter '*.scan') {
        $target = Join-Path $resDir $bundle.Name
        Copy-Item $bundle.FullName $target -Force
        $h1 = (Get-FileHash $bundle.FullName -Algorithm MD5).Hash
        $h2 = (Get-FileHash $target          -Algorithm MD5).Hash
        if ($h1 -ne $h2) { throw "Deploy failed for $($bundle.Name): hashes differ" }
        Write-Host ("    OK  {0,-28} {1}" -f $bundle.Name, $h2.Substring(0, 8))
    }
}

Write-Host ""
Write-Host "==> Done. Reminder: build-release.ps1 zips GameData from git HEAD - commit the bundles"
Write-Host "    before it will carry them into Releases\*.zip."
