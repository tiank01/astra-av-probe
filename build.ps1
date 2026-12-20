[CmdletBinding()]
param([switch]$Test, [switch]$Package, [switch]$DesktopFixture)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Push-Location -LiteralPath $PSScriptRoot
try {
    if (-not [Environment]::Is64BitOperatingSystem) { throw 'Windows x64 required.' }
    $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    $sdk = @(dotnet --list-sdks | Where-Object { $_ -match '^\d+\.\d+\.\d+ \[.+\]$' })[-1]
    if ($sdk -notmatch '^([\d.]+) \[(.+)\]$') { throw 'Install a .NET SDK (8 or later).' }
    $csc = Join-Path $Matches[2] ($Matches[1] + '\Roslyn\bincore\csc.dll')
    $output = 'dist'
    New-Item -Force -ItemType Directory -Path "$output\assets" | Out-Null
    $assets = @(0..9 | ForEach-Object { "$($_)_jackson_0.wav" }) + @('NOTICE.md','CC-BY-SA-4.0.txt')
    foreach ($file in $assets) { Copy-Item -LiteralPath "assets\$file" -Destination "$output\assets\" -Force }

    $references = @('mscorlib','System','System.Core','System.Drawing','System.Xml','System.Web.Extensions',
        'System.Xaml','WPF\WindowsBase','WPF\PresentationCore','WPF\PresentationFramework')
    $common = @('/nologo','/noconfig','/nostdlib+','/langversion:latest','/platform:x64',
        '/deterministic+','/optimize+','/debug-','/warnaserror+','/codepage:65001')
    foreach ($ref in $references) { $common += "/reference:$fw\$ref.dll" }
    $core = @('src/Core.cs','src/Media.cs','src/Wire.cs','src/Probe.cs','src/Offline.cs','src/Report.cs')
    $gui = @('gui/Desktop.cs','/resource:gui/Desktop.xaml,AstraProbe.Desktop.xaml',
        '/win32icon:gui/AstraProbe.ico','/resource:gui/AstraProbe.ico,AstraProbe.ico')
    function Compile([string]$Name, [string]$Target, [string]$Entry, [string[]]$Sources) {
        & dotnet $csc @common "/target:$Target" "/main:AstraProbe.$Entry" "/out:$output/$Name.exe" @core @Sources
        if ($LASTEXITCODE -ne 0) { throw "Compilation failed: $Name" }
    }
    Compile 'AstraProbe.Cli' 'exe' 'Cli' @('cli/Program.cs','/win32icon:gui/AstraProbe.Cli.ico')
    Compile 'AstraProbe' 'winexe' 'Desktop' $gui
    if ($DesktopFixture) {
        # Only this separate test executable can show simulated reports in the desktop UI.
        Compile 'DesktopFixture' 'winexe' 'DesktopFixture' ($gui + @('/define:DESKTOP_FIXTURE','tests/DesktopFixture.cs'))
    }
    if ($Test -or $Package) {
        Compile 'Tests' 'exe' 'Tests' ($gui + @('cli/Program.cs','tests/Main.cs','tests/MediaTests.cs','tests/WireTests.cs','tests/DiagnosticTests.cs'))
        $testArgs = @()
        if ($Package) { $testArgs += '--verify-samples' }
        & .\dist\Tests.exe @testArgs
        if ($LASTEXITCODE -ne 0) { throw 'Offline regression failed.' }
        & .\dist\AstraProbe.Cli.exe self-test
        if ($LASTEXITCODE -ne 0) { throw 'CLI self-test failed.' }
    }
    if ($Package) {
        # No directory wildcard: the archive must never capture test output, logs,
        # an exported report, a stray credential file or unused build artifacts.
        Add-Type -AssemblyName System.IO.Compression
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = Join-Path $PSScriptRoot 'dist\AstraProbe-v0.2.2-win-x64.zip'
        $handle = [IO.File]::Open($zip, [IO.FileMode]::Create)
        try {
            $archive = New-Object IO.Compression.ZipArchive($handle, [IO.Compression.ZipArchiveMode]::Create)
            try {
                $files = [ordered]@{'AstraProbe.exe'='dist/AstraProbe.exe';'AstraProbe.Cli.exe'='dist/AstraProbe.Cli.exe';
                    'LICENSE'='LICENSE';'README.md'='README.md';'docs/verification.md'='docs/verification.md';
                    'docs/desktop.png'='docs/desktop.png'}
                foreach ($file in $assets) { $files["assets/$file"] = "dist/assets/$file" }
                foreach ($name in @('full','receipt','refusal','http-400')) {
                    $sample = "docs/samples/$name.json"
                    $files[$sample] = $sample
                }
                foreach ($item in $files.GetEnumerator()) {
                    $entry = $archive.CreateEntry($item.Key)
                    $entry.LastWriteTime = [DateTimeOffset]::Parse('2026-01-01T00:00:00Z')
                    $source = [IO.File]::OpenRead((Resolve-Path -LiteralPath $item.Value).Path)
                    try {
                        $sink = $entry.Open()
                        try { $source.CopyTo($sink) } finally { $sink.Dispose() }
                    } finally { $source.Dispose() }
                }
            } finally { $archive.Dispose() }
        } finally { $handle.Dispose() }
        Get-FileHash -Algorithm SHA256 -LiteralPath $zip | Format-List
    }
} finally { Pop-Location }
