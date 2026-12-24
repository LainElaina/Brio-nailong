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
    dotnet build Tools/FViewerHost -c Release -p:DebugType=None -p:DebugSymbols=false -p:RestoreLockedMode=true -o "$bin\tools\fviewer"
    if ($LASTEXITCODE) { throw 'FViewer host build failed.' }
    $manifest = Get-Content "$bin\Brio.json" -Raw -Encoding utf8 | ConvertFrom-Json
    if ($manifest.Name -ne 'Brio 奶龙版' -or $manifest.InternalName -ne 'Brio' -or $manifest.DalamudApiLevel -ne 15 -or
        $manifest.AssemblyVersion -ne $version -or [Reflection.AssemblyName]::GetAssemblyName("$bin\Brio.dll").Version.ToString() -ne $version) {
        throw 'Manifest mismatch.'
    }
    $null = New-Item -ItemType Directory -Path $Output -Force
    $file = Join-Path (Resolve-Path $Output).Path "BrioNailong-CN-$version-r7.zip"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $webpExe = Join-Path $bin 'tools\libwebp\img2webp.exe'
    $webpHash = 'A99FEDA6C34649A381E37E999D1318C571AD9F3FC7F2624B093B0C92EC56B5B1'
    if (!(Test-Path $webpExe) -or (Get-FileHash $webpExe).Hash -ne $webpHash) {
        $archive = Join-Path $PSScriptRoot 'Brio\obj\libwebp-1.4.0.zip'
        Invoke-WebRequest 'https://storage.googleapis.com/downloads.webmproject.org/releases/webp/libwebp-1.4.0-windows-x64.zip' -OutFile $archive
        if ((Get-FileHash $archive).Hash -ne '0E77CFD844F9A25EE10C7BC4FEF145A0A855E3BE61F9CE0E1893C27A604DAB81') { throw 'libwebp archive mismatch' }
        $null = New-Item -ItemType Directory -Path (Split-Path $webpExe) -Force
        $vendor = [IO.Compression.ZipFile]::OpenRead($archive)
        try {
            $entry = $vendor.GetEntry('libwebp-1.4.0-windows-x64/bin/img2webp.exe')
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $webpExe, $true)
        } finally { $vendor.Dispose() }
    }
    if ((Get-FileHash $webpExe).Hash -ne $webpHash) { throw 'img2webp checksum mismatch' }
    $zip = [IO.Compression.ZipFile]::Open("$file.tmp", [IO.Compression.ZipArchiveMode]::Create)
    try {
        $deps = Get-Content "$bin\Brio.deps.json" -Raw | ConvertFrom-Json
        foreach ($notice in 'COPYING','PATENTS') {
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, "$PSScriptRoot\ThirdParty\libwebp\$notice", "tools/libwebp/$notice")
        }
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, "$PSScriptRoot\Resources\Images\Nailong.png", 'images/icon.png')
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, "$PSScriptRoot\ThirdParty\Nailong\LICENSE.txt", 'ThirdParty/Nailong/LICENSE.txt')
        $files = @('tools/webp/MagicScaler-LICENSE', 'tools/webp/MagicScaler-notices', 'tools/webp/LICENSE', 'tools/webp/third-party-notices', 'tools/libwebp/img2webp.exe', 'Brio.json', 'Brio.deps.json', 'Brio.dll', 'Brio.API.dll')
        foreach ($asset in 'FViewerHost.exe','FViewerHost.dll','FViewerHost.runtimeconfig.json','FViewerHost.deps.json',
            'Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','runtimes/win-x64/native/WebView2Loader.dll',
            'LICENSE.txt','NOTICE.txt','FViewer-LICENSE.txt','FViewer-NOTICES.md') {
            $files += "tools/fviewer/$asset"
        }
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
