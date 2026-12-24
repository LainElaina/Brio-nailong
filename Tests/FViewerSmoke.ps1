# Run against a trusted, unpacked Windows build. Does not start FFXIV or load Brio.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Sqpack,
    [string]$Bin = (Join-Path $PSScriptRoot '..\Brio\bin\x64\Release'),
    [string]$DalamudHome = "$env:APPDATA\XIVLauncherCN\addon\Hooks\dev"
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath "$Bin\tools\fviewer\FViewerHost.exe").Path
$psi = [Diagnostics.ProcessStartInfo]::new($exe)
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.WindowStyle = 'Hidden'
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.Arguments = "--pipe ""$Sqpack"" ""$DalamudHome\Lumina.dll"""
$p = [Diagnostics.Process]::Start($psi)
function Read-ViewerLine {
    $line = $p.StandardOutput.ReadLineAsync()
    if (!$line.Wait(35000)) { throw 'Renderer timeout' }
    if (!$line.Result) { throw "Renderer exited $($p.StandardError.ReadToEnd())" }
    return $line.Result
}
function Read-ViewerFrame([int]$id) {
    $p.StandardInput.WriteLine("frame $id")
    $line = Read-ViewerLine
    if (!$line.StartsWith("frame $id ")) { throw "Unexpected frame id or renderer error $($line.Split(' ')[0..1])" }
    $png = [Convert]::FromBase64String($line.Split(' ')[2])
    if ($png.Length -lt 1000 -or [BitConverter]::ToString($png,0,8) -ne '89-50-4E-47-0D-0A-1A-0A') { throw 'Invalid PNG' }
    return [Convert]::ToBase64String($png)
}
try {
    if ((Read-ViewerLine) -ne 'ready') { throw 'WebGL startup failed' }
    $p.StandardInput.WriteLine('open 1 vfx/brio_missing.avfx')
    if ((Read-ViewerLine) -notlike 'error 1 *') { throw 'Missing AVFX was accepted' }
    'PASS missing resource'
    $p.StandardInput.WriteLine('open 2 vfx/action/ab_2ast011/eff/abi_as011c2h.avfx')
    $p.StandardInput.WriteLine('open 3 vfx/action/ab_2bw015/eff/ab_2bw015c1c.avfx')
    $line = Read-ViewerLine
    if ($line.StartsWith('loaded 2 ')) { $line = Read-ViewerLine }
    if ($line -ne 'loaded 3 0') { throw "Load failed $line" }
    $p.StandardInput.WriteLine('frame 2')
    $first = Read-ViewerFrame 3
    Start-Sleep -Milliseconds 240
    if ($first -eq (Read-ViewerFrame 3)) { throw 'No animation' }
    'PASS latest resource wins, animated PNG frames'
    $p.StandardInput.WriteLine('pause')
    Start-Sleep -Milliseconds 200
    $still = Read-ViewerFrame 3
    Start-Sleep -Milliseconds 220
    if ($still -ne (Read-ViewerFrame 3)) { throw 'Pause did not hold' }
    $p.StandardInput.WriteLine('view 60 9 5 0')
    Start-Sleep -Milliseconds 150
    $other = Read-ViewerFrame 3
    if ($other -eq $still) { throw 'View did not change' }
    'PASS pause, camera and stage'
    $p.StandardInput.WriteLine('restart')
    Start-Sleep -Milliseconds 180
    if ($other -eq (Read-ViewerFrame 3)) { throw 'Restart did not change image' }
    'PASS restart'
    $p.StandardInput.Close()
    if (!$p.WaitForExit(3000) -or $p.ExitCode -ne 0) { throw 'Unclean exit' }
    'PASS renderer closes on EOF'
} finally {
    if (!$p.HasExited) { $p.Kill($true) }
    $p.Dispose()
}
