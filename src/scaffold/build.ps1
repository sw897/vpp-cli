[CmdletBinding()]
param(
    [string]$SdkRoot = $env:VPP_SDK_ROOT,
    [string]$OutDir
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($SdkRoot)) {
    $SdkRoot = Join-Path $env:ProgramFiles 'Cognex\VisionPro\VisionPro'
}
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
$refs += '/reference:System.Web.Extensions.dll','/reference:System.Drawing.dll','/reference:System.Windows.Forms.dll'
$sources = @(Get-ChildItem -LiteralPath $PSScriptRoot -File -Filter '*.cs' | Sort-Object Name | Select-Object -ExpandProperty FullName)
$target = Join-Path $out 'VppSample.exe'
& $csc /nologo /target:exe /platform:x64 /optimize+ '/langversion:5' /utf8output "/out:$target" $refs $sources
if ($LASTEXITCODE) { throw "Compiler exited with $LASTEXITCODE" }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'VppSample.exe.config') -Destination $out -Force
[IO.File]::WriteAllText((Join-Path $out 'sdk-root.txt'), $sdk, (New-Object System.Text.UTF8Encoding($false)))
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $digest = [BitConverter]::ToString($sha.ComputeHash([IO.File]::ReadAllBytes($target))).Replace('-', '')
    [pscustomobject]@{ Path = $target; Hash = $digest }
}
finally {
    $sha.Dispose()
}
