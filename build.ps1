[CmdletBinding()]
param(
    [string]$SdkRoot = "$env:ProgramFiles\Cognex\VisionPro\VisionPro",
    [string]$OutDir
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = Join-Path $PSScriptRoot 'bin' }
$sdk = (Resolve-Path -LiteralPath $SdkRoot).Path
$out = [IO.Path]::GetFullPath($OutDir)
[void][IO.Directory]::CreateDirectory($out)
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$refs = @('Cognex.VisionPro','Cognex.VisionPro.Core','Cognex.VisionPro.ToolGroup',
    'Cognex.VisionPro.QuickBuild.Core','Cognex.VisionPro.ImageFile') | ForEach-Object {
    '/reference:' + (Resolve-Path -LiteralPath (Join-Path $sdk "ReferencedAssemblies\$_.dll")).Path
}
$refs += '/reference:' + (Resolve-Path -LiteralPath (Join-Path $sdk 'bin\Cognex.Vision.Startup.Net.dll')).Path
$refs += '/reference:' + (Join-Path (Split-Path $csc) 'netstandard.dll')
$refs += '/reference:System.Web.Extensions.dll','/reference:System.Drawing.dll','/reference:System.Windows.Forms.dll','/reference:System.Xml.Linq.dll'
$scaffold = [ordered]@{
    'Common.cs' = 'src\Common.cs'
    'OfflineJob.cs' = 'src\OfflineJob.cs'
    'VppSdk.cs' = 'src\VppSdk.cs'
    'VppCaller.cs' = 'src\scaffold\VppCaller.cs'
    'Program.cs' = 'src\scaffold\Program.cs'
    'build.ps1' = 'src\scaffold\build.ps1'
    'VppSample.exe.config' = 'src\vpp.exe.config'
}
$resources = $scaffold.GetEnumerator() | ForEach-Object {
    "/resource:$(Join-Path $PSScriptRoot $_.Value),Vpp.Scaffold.$($_.Key)"
}
$sources = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -File -Filter '*.cs' | Sort-Object Name | Select-Object -ExpandProperty FullName)
$target = Join-Path $out 'vpp.exe'
& $csc /nologo /target:exe /platform:x64 /optimize+ '/langversion:5' /utf8output "/out:$target" $refs $resources $sources
if ($LASTEXITCODE) { throw "Compiler exited with $LASTEXITCODE" }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'src\vpp.exe.config') -Destination $out -Force
[IO.File]::WriteAllText((Join-Path $out 'sdk-root.txt'), $sdk, (New-Object System.Text.UTF8Encoding($false)))
Get-FileHash -LiteralPath $target -Algorithm SHA256 | Select-Object Path,Hash
