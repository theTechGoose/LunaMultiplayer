using LmpClient.Network;
using LmpClient.Utilities;
using LmpCommon.Modpack;
using LmpCommon.Xml;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace LmpClient.Systems.Mod
{
    public enum ModpackSyncState
    {
        Idle,
        CheckingManifest,
        QuitGame,
        Failed
    }

    /// <summary>
    /// Installs the mods the server requires. Mod files can't be safely installed while KSP is
    /// running (loaded dlls are locked and new ones only load at boot), so the flow is:
    /// 1. Fetch the server manifest and write an install order (ckan tokens + server-served files)
    /// 2. Launch the external installer (a PowerShell window with progress + time remaining)
    /// 3. Quit KSP. The installer waits for the process to end, runs ckan against this game
    ///    directory (mods download from their official sources, versions pinned by the server),
    ///    downloads any server-distributed files, then relaunches KSP
    /// </summary>
    public static class ModpackSyncSystem
    {
        private const string CkanDownloadUrl = "https://github.com/KSP-CKAN/CKAN/releases/latest/download/ckan.exe";

        public static volatile ModpackSyncState State = ModpackSyncState.Idle;
        public static volatile string StatusText = string.Empty;

        private static readonly object SyncLock = new object();

        /// <summary>
        /// True when the server offers a mod store and we know the address to reach it
        /// </summary>
        public static bool SyncAvailable()
        {
            return ModSystem.Singleton.ModControlData != null &&
                   ModSystem.Singleton.ModControlData.ModpackPort > 0 &&
                   NetworkConnection.LastConnectedEndpoint != null;
        }

        public static void StartSync()
        {
            lock (SyncLock)
            {
                if (State == ModpackSyncState.CheckingManifest || State == ModpackSyncState.QuitGame)
                    return;

                State = ModpackSyncState.CheckingManifest;
                StatusText = "Preparing the installer...";

                new Thread(PrepareAndLaunchInstaller) { IsBackground = true, Name = "LMP-ModpackSync" }.Start();
            }
        }

        private static void PrepareAndLaunchInstaller()
        {
            try
            {
                var baseUrl = GetBaseUrl();
                if (baseUrl == null)
                {
                    Fail("Server address unknown. Connect to the server once first.");
                    return;
                }

                ModpackManifest manifest;
                using (var webClient = new WebClient())
                {
                    var manifestXml = webClient.DownloadString($"{baseUrl}/modpack/manifest");
                    manifest = LunaXmlSerializer.ReadXmlFromString<ModpackManifest>(manifestXml);
                }

                var catalog = manifest?.Catalog ?? new List<ModpackCatalogEntry>();
                var ckanTokens = string.Join(" ", catalog
                    .Where(c => c.Enabled && !string.IsNullOrEmpty(c.CkanIdentifiers))
                    .Select(c => c.CkanIdentifiers));

                var fileServedMods = new HashSet<string>(
                    catalog.Where(c => c.Enabled && string.IsNullOrEmpty(c.CkanIdentifiers)).Select(c => c.Name),
                    StringComparer.OrdinalIgnoreCase);

                var serverFiles = (manifest?.Files ?? new List<ModpackFile>())
                    .Where(f => !string.IsNullOrEmpty(f.Mod) &&
                                f.Mod.Split('|').Any(m => fileServedMods.Contains(m)) &&
                                SanitizeRelativePath(f.FilePath) != null)
                    .ToList();

                //Conflicting-mod cleanup: enabled mods can declare GameData paths to delete first
                var removePaths = catalog
                    .Where(c => c.Enabled && !string.IsNullOrEmpty(c.RemovePaths))
                    .SelectMany(c => c.RemovePaths.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                    .Select(SanitizeRelativePath)
                    .Where(p => p != null)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (string.IsNullOrEmpty(ckanTokens) && serverFiles.Count == 0)
                {
                    Fail("The server does not require any mods right now.");
                    return;
                }

                var toolDir = CommonUtil.CombinePaths(MainSystem.KspPath, "LMPModpack");
                Directory.CreateDirectory(toolDir);

                var order = new ModpackInstallOrder
                {
                    BaseUrl = baseUrl,
                    GameDir = MainSystem.KspPath.TrimEnd('\\', '/'),
                    KspExe = CommonUtil.CombinePaths(MainSystem.KspPath, "KSP_x64.exe"),
                    CkanExeUrl = CkanDownloadUrl,
                    CkanTokens = ckanTokens,
                    RemovePaths = removePaths,
                    Files = serverFiles
                };

                var orderPath = Path.Combine(toolDir, "install-order.xml");
                LunaXmlSerializer.WriteToXmlFile(order, orderPath);

                var scriptPath = Path.Combine(toolDir, "lmp-mod-installer.ps1");
                File.WriteAllText(scriptPath, InstallerScript);

                LunaLog.Log($"[LMP]: Launching mod installer. Ckan order: {ckanTokens}. Server files: {serverFiles.Count}");

                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" \"{orderPath}\"",
                    UseShellExecute = true,
                    WorkingDirectory = MainSystem.KspPath
                });

                StatusText = "Installer started. Closing KSP...";
                State = ModpackSyncState.QuitGame;
            }
            catch (Exception e)
            {
                Fail($"Could not start the installer: {e.Message}");
                LunaLog.LogError($"[LMP]: Modpack sync error: {e}");
            }
        }

        #region Helpers

        private static string GetBaseUrl()
        {
            var endpoint = NetworkConnection.LastConnectedEndpoint;
            var modControl = ModSystem.Singleton.ModControlData;
            if (endpoint == null || modControl == null || modControl.ModpackPort <= 0)
                return null;

            var host = endpoint.Address.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{endpoint.Address}]"
                : endpoint.Address.ToString();

            return $"http://{host}:{modControl.ModpackPort}";
        }

        /// <summary>
        /// The manifest comes from the network, so only clean GameData relative paths make it
        /// into the install order. Rejects escapes and writes into the stock or LMP folders
        /// </summary>
        private static string SanitizeRelativePath(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath)) return null;

            var normalized = relativePath.Replace('\\', '/');
            if (normalized.StartsWith("/") || normalized.Contains("..") || normalized.Contains(":"))
                return null;

            var root = normalized.Split('/')[0].ToLowerInvariant();
            if (root == "squad" || root == "squadexpansion" || root == "lunamultiplayer" || root == "000_harmony")
                return null;

            return normalized;
        }

        private static void Fail(string reason)
        {
            State = ModpackSyncState.Failed;
            StatusText = reason;
        }

        #endregion

        /// <summary>
        /// The external installer. Runs in its own PowerShell window: waits for KSP to exit,
        /// installs the ckan order (ckan prints download %, speed and time remaining), downloads
        /// the server-distributed files with a progress bar and ETA, then relaunches KSP.
        /// On any failure the window stays open with the error and KSP is not relaunched
        /// </summary>
        private const string InstallerScript = @"
param([string]$OrderPath)
$ErrorActionPreference = 'Stop'
try { $Host.UI.RawUI.WindowTitle = 'LMP Mod Installer' } catch {}

function Fail($msg) {
    #If the LMP-shipped Harmony was moved aside for the CKAN handover, put it back
    if ($script:harmonyBackup -and (Test-Path $script:harmonyBackup) -and -not (Test-Path (Join-Path $gameDir 'GameData\000_Harmony'))) {
        Write-Host 'Restoring the original 000_Harmony folder...' -ForegroundColor Yellow
        Move-Item $script:harmonyBackup (Join-Path $gameDir 'GameData\000_Harmony')
    }
    Write-Host """"
    Write-Host $msg -ForegroundColor Red
    Write-Host 'KSP was NOT relaunched. Fix the problem and run this installer again,' -ForegroundColor Yellow
    Write-Host 'or just relaunch KSP and press the install button once more.' -ForegroundColor Yellow
    Read-Host 'Press Enter to close'
    exit 1
}

try {
    $x = [xml](Get-Content -Raw $OrderPath)
} catch { Fail ""Could not read install order: $OrderPath"" }
$o = $x.ModpackInstallOrder
$gameDir = $o.GameDir
$baseUrl = $o.BaseUrl

$tokens = @()
if ($o.CkanTokens -and $o.CkanTokens.Trim()) { $tokens = $o.CkanTokens.Trim() -split ' +' }
$files = @()
if ($o.Files -and $o.Files.ModpackFile) { $files = @($o.Files.ModpackFile) }

Write-Host '============================================' -ForegroundColor Cyan
Write-Host '  Luna Multiplayer - mod installer' -ForegroundColor Cyan
Write-Host '============================================' -ForegroundColor Cyan
Write-Host ""Game:   $gameDir""
Write-Host ""Mods:   $($tokens.Count) via CKAN, $($files.Count) file(s) from the game server""
Write-Host """"
Write-Host 'Waiting for KSP to close...'
while (Get-Process KSP_x64 -ErrorAction SilentlyContinue) { Start-Sleep -Seconds 2 }
Start-Sleep -Seconds 2
Write-Host 'KSP closed.' -ForegroundColor Green

if ($tokens.Count -gt 0) {
    $ckanDir = Join-Path $gameDir 'LMPModpack'
    $ckan = Join-Path $ckanDir 'ckan.exe'
    if (-not (Test-Path $ckan)) {
        Write-Host """"
        Write-Host 'Downloading ckan.exe (one time, from the official CKAN project)...' -ForegroundColor Cyan
        & ""$env:SystemRoot\System32\curl.exe"" -L --fail -o $ckan 'https://github.com/KSP-CKAN/CKAN/releases/latest/download/ckan.exe'
        if ($LASTEXITCODE -ne 0) { Fail 'Could not download ckan.exe. Check your internet connection.' }
    }

    Write-Host """"
    Write-Host 'Step 1/3: Updating the CKAN mod registry...' -ForegroundColor Cyan
    & $ckan update --gamedir $gameDir --headless
    if ($LASTEXITCODE -ne 0) { Fail 'ckan update failed - see the output above.' }

    #LMP ships GameData\000_Harmony itself, but several mods depend on the identical Harmony2
    #package from CKAN, and CKAN refuses to overwrite files it does not own. Hand the folder
    #over: move the LMP copy aside so CKAN installs and owns Harmony from now on. If CKAN
    #doesn't need Harmony (or fails), the original is restored
    $script:harmonyBackup = $null
    $harmonyDir = Join-Path $gameDir 'GameData\000_Harmony'
    $ckanOwnsHarmony = $false
    try { $ckanOwnsHarmony = ((& $ckan list --gamedir $gameDir --porcelain 2>$null) -join ' ') -match 'Harmony2' } catch {}
    if ((Test-Path $harmonyDir) -and -not $ckanOwnsHarmony) {
        Write-Host 'Handing the 000_Harmony folder over to CKAN management...' -ForegroundColor Yellow
        $script:harmonyBackup = Join-Path $gameDir 'LMPModpack\000_Harmony.backup'
        if (Test-Path $script:harmonyBackup) { Remove-Item $script:harmonyBackup -Recurse -Force -Confirm:$false }
        Move-Item $harmonyDir $script:harmonyBackup
    }

    Write-Host """"
    Write-Host 'Step 2/3: Installing mods through CKAN.' -ForegroundColor Cyan
    Write-Host 'CKAN shows download speed and time remaining below as it works:' -ForegroundColor Cyan
    Write-Host """"
    & $ckan install --gamedir $gameDir --headless --no-recommends @tokens
    if ($LASTEXITCODE -ne 0) { Fail 'CKAN could not install the mods - see the output above.' }

    #CKAN succeeded. If it did not install Harmony itself (nothing needed it), restore the original
    if ($script:harmonyBackup -and (Test-Path $script:harmonyBackup)) {
        if (-not (Test-Path $harmonyDir)) {
            Move-Item $script:harmonyBackup $harmonyDir
        } else {
            Remove-Item $script:harmonyBackup -Recurse -Force -Confirm:$false
        }
        $script:harmonyBackup = $null
    }
} else {
    Write-Host 'No CKAN mods in this order.'
}

#Conflicting-mod cleanup declared by the server (e.g. stock EVE configs replaced by volumetrics)
$removePaths = @()
if ($o.RemovePaths -and $o.RemovePaths.string) { $removePaths = @($o.RemovePaths.string) }
foreach ($rp in $removePaths) {
    if (-not $rp) { continue }
    $clean = $rp -replace '/', '\'
    if ($clean -match '\.\.' -or $clean -match ':' -or $clean.StartsWith('\')) { continue }
    $root = ($clean -split '\\')[0].ToLower()
    if ($root -in @('squad','squadexpansion','lunamultiplayer','000_harmony')) { continue }
    $target = Join-Path (Join-Path $gameDir 'GameData') $clean
    if (Test-Path $target) {
        Write-Host ""Removing conflicting mod files: GameData\$clean"" -ForegroundColor Yellow
        Remove-Item $target -Recurse -Force -Confirm:$false
    }
}

if ($files.Count -gt 0) {
    Write-Host """"
    Write-Host 'Step 3/3: Downloading files from the game server...' -ForegroundColor Cyan
    $staging = Join-Path $gameDir 'LMPModpackStaging'
    if (-not (Test-Path $staging)) { New-Item -ItemType Directory -Path $staging | Out-Null }

    $totalBytes = 0; foreach ($f in $files) { $totalBytes += [long]$f.Size }
    $doneBytes = 0
    $i = 0
    $sw = [System.Diagnostics.Stopwatch]::StartNew()

    foreach ($f in $files) {
        $i++
        $pct = [int](100 * $doneBytes / [Math]::Max(1, $totalBytes))
        $eta = 'estimating time left...'
        if ($doneBytes -gt 0 -and $sw.Elapsed.TotalSeconds -gt 1) {
            $rate = $doneBytes / $sw.Elapsed.TotalSeconds
            $left = [int](($totalBytes - $doneBytes) / [Math]::Max(1, $rate))
            $eta = ""about $([int]($left / 60)) min $($left % 60) sec left""
        }
        Write-Progress -Activity 'Downloading mods from the game server' -Status ""$i of $($files.Count): $($f.FilePath) - $eta"" -PercentComplete $pct
        $dest = Join-Path $staging ($f.Sha -replace '-','')
        & ""$env:SystemRoot\System32\curl.exe"" -s --fail -o $dest ""$baseUrl/modpack/file/$([uri]::EscapeDataString($f.Sha))""
        if ($LASTEXITCODE -ne 0) { Fail ""Download failed: $($f.FilePath). Is the server still running?"" }
        $hash = (Get-FileHash $dest -Algorithm SHA256).Hash
        if ($hash -ne ($f.Sha -replace '-','')) { Fail ""File verification failed: $($f.FilePath)"" }
        $doneBytes += [long]$f.Size
    }
    Write-Progress -Activity 'Downloading mods from the game server' -Completed

    Write-Host 'Installing the files into GameData...'
    foreach ($f in $files) {
        $rel = $f.FilePath -replace '/', '\'
        if ($rel -match '\.\.' -or $rel -match ':') { continue }
        $target = Join-Path (Join-Path $gameDir 'GameData') $rel
        $tdir = Split-Path $target -Parent
        if (-not (Test-Path $tdir)) { New-Item -ItemType Directory -Path $tdir -Force | Out-Null }
        Copy-Item (Join-Path $staging ($f.Sha -replace '-','')) $target -Force
    }
    try { Remove-Item $staging -Recurse -Force -Confirm:$false } catch {}
}

Write-Host """"
Write-Host 'All mods installed.' -ForegroundColor Green
Write-Host 'Relaunching KSP in 3 seconds... (loading will take longer than usual with new mods)'
Start-Sleep -Seconds 3
Start-Process -FilePath $o.KspExe -WorkingDirectory $gameDir
exit 0
";
    }
}
