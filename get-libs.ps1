# Downloads the libraries SpotSearch builds against (from nuget.org) into .\lib.
# Run once before build.ps1:   .\get-libs.ps1
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$Root = $PSScriptRoot
$Lib  = Join-Path $Root 'lib'
$DepsDir = Join-Path $Lib 'deps'
New-Item -ItemType Directory -Force -Path $Lib, $DepsDir | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Get-Package($id, $version) {
    $zip = Join-Path $Lib "$id.$version.zip"
    if (-not (Test-Path $zip)) {
        $url = "https://www.nuget.org/api/v2/package/$id/$version"
        Write-Host "Downloading $id $version"
        Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
    }
    $dir = Join-Path $Lib "$id.$version"
    if (-not (Test-Path $dir)) { [IO.Compression.ZipFile]::ExtractToDirectory($zip, $dir) }
    return $dir
}

# PdfPig (reads text from PDFs), Apache-2.0
$pdf = Get-Package 'PdfPig' '0.1.16'
$pkg = Join-Path $Lib 'pkg'
if (Test-Path $pkg) { Remove-Item $pkg -Recurse -Force }
Copy-Item $pdf $pkg -Recurse

# Its .NET Framework dependencies, MIT
$packages = @(
    @{ Id = 'Microsoft.Bcl.HashCode';                 Ver = '6.0.0'; Tfm = 'net462' },
    @{ Id = 'System.Memory';                          Ver = '4.6.0'; Tfm = 'net462' },
    @{ Id = 'System.Buffers';                         Ver = '4.6.0'; Tfm = 'net462' },
    @{ Id = 'System.Numerics.Vectors';                Ver = '4.6.0'; Tfm = 'net462' },
    @{ Id = 'System.Runtime.CompilerServices.Unsafe'; Ver = '6.1.0'; Tfm = 'net462' }
)
foreach ($d in $packages) {
    $dir = Get-Package $d.Id $d.Ver
    $dll = Get-ChildItem (Join-Path $dir 'lib') -Recurse -Filter "$($d.Id).dll" |
           Where-Object { $_.Directory.Name -like 'net4*' } | Sort-Object { $_.Directory.Name } | Select-Object -Last 1
    if (-not $dll) { throw "No .NET Framework build of $($d.Id) found" }
    Copy-Item $dll.FullName $DepsDir -Force
}
Write-Host "Libraries ready in $Lib" -ForegroundColor Green
