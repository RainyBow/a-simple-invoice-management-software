param(
    [string]$Output = (Join-Path $PSScriptRoot (([char]0x53D1).ToString() + [char]0x7968 + [char]0x7BA1 + [char]0x7406 + '.exe')),
    [string]$ReferenceRoot = (Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8')
)
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (!(Test-Path (Join-Path $framework 'csc.exe'))) {
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
}
$sdk = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\UnionMetadata'
$winmd = Get-ChildItem $sdk -Filter Windows.winmd -Recurse -File |
    Where-Object { $_.Directory.Name -match '^10\.' } |
    Sort-Object { [version]$_.Directory.Name } -Descending |
    Select-Object -First 1
if (!$winmd) { throw 'Install a Windows 10 or Windows 11 SDK to build from source.' }
$runtime = Join-Path $ReferenceRoot 'Facades\System.Runtime.dll'
if (!(Test-Path $runtime)) { throw 'Install the .NET Framework 4.8 Developer Pack or supply -ReferenceRoot.' }
$packageCache = Join-Path ([IO.Path]::GetTempPath()) 'InvoiceDesk.Build'
New-Item -ItemType Directory -Force -Path $packageCache | Out-Null

function Get-Package($id, $version) {
    $destination = Join-Path $packageCache "$id-$version"
    if (!(Test-Path (Join-Path $destination 'lib'))) {
        $archive = Join-Path $packageCache "$id-$version.zip"
        & curl.exe -fsSL "https://api.nuget.org/v3-flatcontainer/$id/$version/$id.$version.nupkg" -o $archive
        if ($LASTEXITCODE -ne 0) { throw "Could not download $id $version." }
        Expand-Archive -LiteralPath $archive -DestinationPath $destination -Force
    }
    return $destination
}

$packages = @(
    @{ Id = 'pdfpig'; Version = '0.1.16'; Framework = 'net471' },
    @{ Id = 'microsoft.bcl.hashcode'; Version = '6.0.0'; Framework = 'net462' },
    @{ Id = 'system.memory'; Version = '4.6.0'; Framework = 'net462' },
    @{ Id = 'system.buffers'; Version = '4.6.0'; Framework = 'net462' },
    @{ Id = 'system.numerics.vectors'; Version = '4.6.0'; Framework = 'net462' },
    @{ Id = 'system.runtime.compilerservices.unsafe'; Version = '6.1.0'; Framework = 'net462' }
)
$embedded = foreach ($package in $packages) {
    $packagePath = Get-Package $package.Id $package.Version
    foreach ($dll in Get-ChildItem (Join-Path $packagePath "lib\$($package.Framework)") -Filter *.dll -File) {
        if ($dll.BaseName -eq 'UglyToad.PdfPig.Package') { continue }
        "/resource:$($dll.FullName),Libraries.$($dll.Name)"
        if ($dll.BaseName.StartsWith('UglyToad.') -or $dll.BaseName -eq 'System.Memory') { "/reference:$($dll.FullName)" }
    }
    if ($package.Id -eq 'pdfpig') {
        $license = Join-Path $packagePath 'Apache-2.0.txt'
        if (!(Test-Path $license)) {
            & curl.exe -fsSL 'https://www.apache.org/licenses/LICENSE-2.0.txt' -o $license
            if ($LASTEXITCODE -ne 0) { throw 'Could not download the PdfPig license text.' }
        }
        "/resource:$license,Notices.PdfPig.txt"
    } else {
        foreach ($notice in Get-ChildItem $packagePath -File | Where-Object Name -Match '^(LICENSE|THIRD-PARTY-NOTICES).*(txt|md)$') {
            "/resource:$($notice.FullName),Notices.$($package.Id).$($notice.Name)"
        }
    }
}
$sources = @(Get-ChildItem (Join-Path $PSScriptRoot 'src') -Filter *.cs -File | ForEach-Object FullName)
$icon = Join-Path $PSScriptRoot 'src\Invoice.ico'
$options = @('/nologo', '/utf8output', '/target:winexe', '/platform:anycpu', '/optimize+', '/codepage:65001',
    "/out:$Output", "/win32icon:$icon", '/reference:System.dll', '/reference:System.Core.dll',
    '/reference:System.Drawing.dll', '/reference:System.Windows.Forms.dll', '/reference:System.Web.Extensions.dll',
    "/reference:$($winmd.FullName)", "/reference:$runtime", "/reference:$framework\System.Runtime.WindowsRuntime.dll",
    "/reference:$framework\System.Runtime.InteropServices.WindowsRuntime.dll")
& (Join-Path $framework 'csc.exe') @options @embedded @sources
if ($LASTEXITCODE -ne 0) { throw 'Compilation failed.' }
