# Builds the mod, MoonServer.exe and the setup for players:
#   powershell -ExecutionPolicy Bypass -File build.ps1 [-GameDir "folder"] [-Out folder]
#
# Needs the .NET SDK (8 or newer) and Windows. Without -GameDir the mod is compiled against the empty reference assemblies in "refs".
# With -GameDir (a copy of the game with BepInEx that has been started once) it is compiled against the real libraries.
param([string]$GameDir, [string]$Out)
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$root = $PSScriptRoot
if (-not $Out) { $Out = Join-Path $root 'dist' }
$version = (Get-Content (Join-Path $root 'VERSION') -Raw).Trim()
$tmp = Join-Path ([IO.Path]::GetTempPath()) ('moonbuild_' + [Guid]::NewGuid().ToString('N'))
$pay = Join-Path $tmp 'payload'
$utf8 = New-Object Text.UTF8Encoding $false
try {
    New-Item -ItemType Directory -Force $pay, $Out | Out-Null
    # 1. Mod loader, unchanged
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $loader = Get-ChildItem (Join-Path $root 'loader') -Filter 'BepInEx*.zip' | Select-Object -First 1
    [IO.Compression.ZipFile]::ExtractToDirectory($loader.FullName, $pay)
    # 2. Mod
    if ($GameDir) { $where = @("-p:GameDir=$GameDir") } else { $where = @("-p:GameDir=$pay", "-p:InteropDir=$(Join-Path $root 'refs')") }
    foreach ($p in 'Compat\MoonDedicated.Compat', 'Mod\MoonDedicated') {
        $name = Split-Path $p -Leaf
        & dotnet build (Join-Path $root "src\$p.csproj") -c Release -v q --nologo $where "-p:BaseIntermediateOutputPath=$tmp/obj/$name/" "-p:OutputPath=$tmp/bin/$name/"
        if ($LASTEXITCODE) { throw "$name does not build" }
    }
    # 3. Files of the mod; server and players get the same package
    Get-ChildItem (Join-Path $pay 'BepInEx\core') -Filter '*.xml' | Remove-Item
    Move-Item (Join-Path $pay 'changelog.txt') (Join-Path $pay 'BepInEx\changelog.txt')
    $own = Join-Path $pay 'BepInEx\plugins\MoonDedicated'
    New-Item -ItemType Directory -Force $own, (Join-Path $pay 'BepInEx\patchers'), (Join-Path $pay 'BepInEx\config') | Out-Null
    Copy-Item "$tmp\bin\MoonDedicated\MoonDedicated.dll" $own
    Copy-Item "$tmp\bin\MoonDedicated.Compat\MoonDedicated.Compat.dll" (Join-Path $pay 'BepInEx\patchers')
    Copy-Item (Join-Path $root 'LICENSE') $own
    Copy-Item (Join-Path $root 'licenses') $own -Recurse
    # No black log window next to the game; BepInEx adds everything else by itself.
    Copy-Item (Join-Path $root 'loader\BepInEx.cfg') (Join-Path $pay 'BepInEx\config')
    # 4. Package (with / in the names) and programs
    $zip = Join-Path $tmp 'payload.zip'
    $z = [IO.Compression.ZipFile]::Open($zip, 'Create')
    Get-ChildItem $pay -Recurse -File | ForEach-Object { [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($z, $_.FullName, $_.FullName.Substring($pay.Length + 1).Replace('\', '/'), 'Optimal') }
    $z.Dispose()
    $info = Join-Path $tmp 'version.cs'
    [IO.File]::WriteAllText($info, "[assembly: System.Reflection.AssemblyVersion(`"$version.0`")] [assembly: System.Reflection.AssemblyFileVersion(`"$version.0`")]", $utf8)
    $ico = Join-Path $tmp 'icon.ico'; $draw = Join-Path $tmp 'icon.exe'
    & $csc /nologo /target:exe "/out:$draw" /r:System.Drawing.dll (Join-Path $root 'src\Installer\icon.cs'); if ($LASTEXITCODE) { throw 'icon.cs' }
    & $draw $ico
    $common = '/nologo', '/optimize+', '/platform:anycpu', '/codepage:65001', "/win32icon:$ico", "/win32manifest:$(Join-Path $root 'src\Installer\app.manifest')", "/resource:$zip,payload.zip",
        '/r:System.dll', '/r:System.Core.dll', '/r:System.IO.Compression.dll', '/r:System.Web.Extensions.dll', $info, (Join-Path $root 'src\Shared\Game.cs'), (Join-Path $root 'src\Shared\Common.cs')
    $cfg = Join-Path $root 'src\Server'
    & $csc /target:exe "/out:$Out\MoonServer.exe" "/resource:$cfg\server.cfg,server.cfg" "/resource:$cfg\server.de.cfg,server.de.cfg" $common "$cfg\MoonServer.cs"
    if ($LASTEXITCODE) { throw 'MoonServer.cs' }
    & $csc /target:winexe "/out:$Out\MoonSweepers-Mod-Setup.exe" /r:System.Drawing.dll /r:System.Windows.Forms.dll $common (Join-Path $root 'src\Installer\Installer.cs')
    if ($LASTEXITCODE) { throw 'Installer.cs' }
    $files = 'MoonSweepers-Mod-Setup.exe', 'MoonServer.exe'
    $sums = $files | ForEach-Object { (Get-FileHash (Join-Path $Out $_) -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + $_ }
    [IO.File]::WriteAllText((Join-Path $Out 'SHA256SUMS.txt'), ($sums -join "`n") + "`n", $utf8)
    Write-Host "Version $version"
    $sums
} finally { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue }
