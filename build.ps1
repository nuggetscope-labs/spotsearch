# Builds SpotSearch.exe, the Inno Setup installer, and the pendrive package.
#   .\build.ps1              -> app + installer + pendrive folder
#   .\build.ps1 -AppOnly     -> just compile SpotSearch.exe
param([switch]$AppOnly)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Root    = $PSScriptRoot
$Net     = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$Csc     = Join-Path $Net 'csc.exe'
$Wpf     = Join-Path $Net 'WPF'
$WinMd   = 'C:\Windows\System32\WinMetadata'
$PdfLib  = Join-Path $Root 'lib\pkg\lib\net471'
$DepsLib = Join-Path $Root 'lib\deps'
$Icon    = Join-Path $Root 'installer\SpotSearch.ico'
$Manifest= Join-Path $Root 'src\app.manifest'

$AppOutDir = Join-Path $Root 'build\app'
$DistDir   = Join-Path $Root 'dist'
if (Test-Path $AppOutDir) { Remove-Item $AppOutDir -Recurse -Force }
New-Item -ItemType Directory -Path $AppOutDir -Force | Out-Null
New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
if (-not (Test-Path $Icon)) { & (Join-Path $Root 'installer\make-icon.ps1') -OutPath $Icon }

# 1. Libraries next to the exe (only the PdfPig parts that are used, plus their dependencies)
$pdfDlls = 'UglyToad.PdfPig.dll','UglyToad.PdfPig.Core.dll','UglyToad.PdfPig.Tokens.dll','UglyToad.PdfPig.Tokenization.dll','UglyToad.PdfPig.Fonts.dll'
foreach ($d in $pdfDlls) { Copy-Item (Join-Path $PdfLib $d) $AppOutDir -Force }
Copy-Item -Path (Join-Path $DepsLib '*.dll') -Destination $AppOutDir -Force

# 2. Compile SpotSearch.exe
$AppExe  = Join-Path $AppOutDir 'SpotSearch.exe'
$Sources = Get-ChildItem (Join-Path $Root 'src\*.cs') | ForEach-Object { $_.FullName }
$Refs = @(
    "$Wpf\PresentationFramework.dll", "$Wpf\PresentationCore.dll", "$Wpf\WindowsBase.dll",
    "$Net\System.Xaml.dll", "$Net\System.Windows.Forms.dll", "$Net\System.Drawing.dll",
    "$Net\System.Web.Extensions.dll", "$Net\System.IO.Compression.dll", "$Net\System.IO.Compression.FileSystem.dll",
    "$Net\System.Xml.dll", "$Net\System.Core.dll", "$Net\Microsoft.CSharp.dll",
    "$Net\System.Runtime.dll", "$Net\System.Runtime.InteropServices.WindowsRuntime.dll",
    "$WinMd\Windows.Foundation.winmd", "$WinMd\Windows.Media.winmd", "$WinMd\Windows.Graphics.winmd",
    "$WinMd\Windows.Storage.winmd", "$WinMd\Windows.Globalization.winmd",
    "$PdfLib\UglyToad.PdfPig.dll", "$PdfLib\UglyToad.PdfPig.Core.dll", "$PdfLib\UglyToad.PdfPig.Tokens.dll",
    "$DepsLib\System.Memory.dll", "$DepsLib\Microsoft.Bcl.HashCode.dll", "$DepsLib\System.Buffers.dll",
    "$DepsLib\System.Numerics.Vectors.dll", "$DepsLib\System.Runtime.CompilerServices.Unsafe.dll"
)
$cscArgs = @('/nologo', '/target:winexe', '/optimize+', '/platform:x64', '/warn:3',
             "/win32icon:$Icon", "/win32manifest:$Manifest", "/out:$AppExe")
foreach ($r in $Refs) { $cscArgs += "/reference:$r" }
$cscArgs += $Sources

Write-Host 'Compiling SpotSearch.exe...' -ForegroundColor Cyan
& $Csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "SpotSearch.exe compilation failed with code $LASTEXITCODE" }
Write-Host "Built $AppExe" -ForegroundColor Green
if ($AppOnly) { return }

# 3. Installer (Inno Setup)
$Iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
        Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $Iscc) { throw 'Inno Setup 6 not found. Install it with: winget install JRSoftware.InnoSetup' }
Write-Host 'Building installer...' -ForegroundColor Cyan
& $Iscc /Q (Join-Path $Root 'installer\SpotSearch.iss')
if ($LASTEXITCODE -ne 0) { throw "Installer build failed with code $LASTEXITCODE" }
$SetupExe = Join-Path $DistDir 'SpotSearch-Setup.exe'
Write-Host ("Installer ready: {0} ({1:N1} MB)" -f $SetupExe, ((Get-Item $SetupExe).Length / 1MB)) -ForegroundColor Green

# 4. Pendrive package: installer + portable folder + README
$Pendrive = Join-Path (Split-Path $Root -Parent) 'SpotSearch_Pendrive'
$Portable = Join-Path $Pendrive 'Portable'
New-Item -ItemType Directory -Path $Portable -Force | Out-Null
Get-ChildItem $Portable -File | Remove-Item -Force
Copy-Item (Join-Path $AppOutDir '*') $Portable -Force
Copy-Item $SetupExe $Pendrive -Force
Copy-Item (Join-Path $Root 'installer\README.txt') (Join-Path $Pendrive 'README.txt') -Force
Write-Host "Pendrive package updated: $Pendrive" -ForegroundColor Green
