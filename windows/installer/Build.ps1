[CmdletBinding()]
param(
    [string]$InnoCompiler = 'ISCC.exe',
    [string]$DotNet = 'dotnet',
    [string]$Output = (Join-Path $PSScriptRoot '..\dist')
)

$ErrorActionPreference = 'Stop'
$compiler = (Get-Command -Name $InnoCompiler -CommandType Application -ErrorAction Stop).Source
$dotnetExe = (Get-Command -Name $DotNet -CommandType Application -ErrorAction Stop).Source
$project = Join-Path $PSScriptRoot '..\BoviID.Windows\BoviID.Windows.csproj'
$script = Join-Path $PSScriptRoot 'BoviID.iss'
$outputDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$publish = Join-Path ([IO.Path]::GetTempPath()) ('boviid-publish-' + [Guid]::NewGuid().ToString('N'))
try {
    & $dotnetExe publish $project -c Release -r win-x64 --self-contained true -o $publish
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)." }

    $licenses = Join-Path $publish 'licenses\dotnet'
    [IO.Directory]::CreateDirectory($licenses) | Out-Null
    $dotnetDir = Split-Path $dotnetExe -Parent
    foreach ($file in @('LICENSE.txt', 'ThirdPartyNotices.txt')) {
        Copy-Item -LiteralPath (Join-Path $dotnetDir $file) -Destination $licenses
    }

    & $compiler "/DPublishDir=$publish" "/DBuildOutput=$outputDir" $script
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed (exit $LASTEXITCODE)." }

    Get-Item -LiteralPath (Join-Path $outputDir 'BoviID-Setup-win-x64.exe')
}
finally {
    if (Test-Path -LiteralPath $publish) {
        $resolved = (Resolve-Path -LiteralPath $publish).Path
        $tempRoot = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path.TrimEnd('\') + '\'
        if ($resolved.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -and
            (Split-Path $resolved -Leaf) -match '^boviid-publish-[a-f0-9]{32}$') {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
