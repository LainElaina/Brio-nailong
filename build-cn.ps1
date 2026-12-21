[CmdletBinding()]
param(
    [string] $DalamudHome = "$env:APPDATA\XIVLauncherCN\addon\Hooks\dev",
    [string] $Output = (Join-Path $PSScriptRoot '..\release')
)
$ErrorActionPreference = 'Stop'
$oldPath = $env:PATH
$oldHome = $env:DALAMUD_HOME
$oldRoot = $env:DOTNET_ROOT
Push-Location $PSScriptRoot
try {
    $local = "$env:LOCALAPPDATA\Microsoft\dotnet"
    if (Test-Path "$local\sdk\10.*") {
        $env:PATH = "$local;$oldPath"
        $env:DOTNET_ROOT = $local
    }
    if ((dotnet --version) -notmatch '^10\.') { throw 'Install the .NET 10 SDK first.' }
    $env:DALAMUD_HOME = (Resolve-Path -LiteralPath $DalamudHome).Path
    $hostVersion = (Get-Item "$env:DALAMUD_HOME\Dalamud.dll").VersionInfo.ProductVersion
    if ($hostVersion -notmatch '^15\.') { throw "Expected Dalamud API 15, found $hostVersion" }
    $version = (Get-Content -Raw -Encoding utf8 Brio/Brio.json | ConvertFrom-Json).AssemblyVersion
    dotnet build brio.slnx -c Release -p:DebugType=None -p:DebugSymbols=false "-p:Version=$version" -p:RestoreLockedMode=true
    if ($LASTEXITCODE) { throw 'Build failed.' }
    $bin = (Resolve-Path 'Brio/bin/x64/Release').Path
    $manifest = Get-Content "$bin\Brio.json" -Raw -Encoding utf8 | ConvertFrom-Json
    if ($manifest.Name -ne 'Brio Plus' -or $manifest.InternalName -ne 'Brio' -or $manifest.DalamudApiLevel -ne 15 -or
        $manifest.AssemblyVersion -ne $version -or [Reflection.AssemblyName]::GetAssemblyName("$bin\Brio.dll").Version.ToString() -ne $version) {
        throw 'Manifest mismatch.'
    }
    $null = New-Item -ItemType Directory -Path $Output -Force
    $file = Join-Path (Resolve-Path $Output).Path "BrioPlus-CN-$version.zip"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::Open("$file.tmp", [IO.Compression.ZipArchiveMode]::Create)
    try {
        $deps = Get-Content "$bin\Brio.deps.json" -Raw | ConvertFrom-Json
        $files = @('Brio.json', 'Brio.deps.json', 'Brio.dll', 'Brio.API.dll')
        foreach ($dep in $deps.targets.($deps.runtimeTarget.name).PSObject.Properties.Value) {
            foreach ($asset in $dep.runtime.PSObject.Properties.Name) {
                if ($asset) { $files += [IO.Path]::GetFileName($asset) }
            }
            foreach ($asset in $dep.runtimeTargets.PSObject.Properties.Name) {
                if ($asset -like 'runtimes/win-x64/*') { $files += $asset }
            }
        }
        foreach ($item in ($files | Sort-Object -Unique)) {
            if ($item -match '^(Dalamud|FFXIVClientStructs)') { throw "Unexpected host file $item" }
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, "$bin\$item", $item)
        }
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, "$PSScriptRoot\LICENSE", 'LICENSE.txt')
    } finally { $zip.Dispose() }
    Move-Item -LiteralPath "$file.tmp" -Destination $file -Force
    Get-FileHash -LiteralPath $file -Algorithm SHA256 | Format-List
} finally {
    Pop-Location
    $env:PATH = $oldPath
    $env:DOTNET_ROOT = $oldRoot
    $env:DALAMUD_HOME = $oldHome
}
