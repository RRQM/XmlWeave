param([switch]$Aot, [switch]$Benchmarks, [string]$Runtime = 'win-x64')
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet 失败：$args" }
}
Invoke-DotNet test (Join-Path $PSScriptRoot 'src\XmlWeave.slnx') -c Release
Invoke-DotNet pack (Join-Path $PSScriptRoot 'src\XmlWeave\XmlWeave.csproj') -c Release -o artifacts
$feed = Join-Path $PSScriptRoot 'artifacts'
$version = Invoke-DotNet msbuild (Join-Path $PSScriptRoot 'src\XmlWeave\XmlWeave.csproj') '-getProperty:Version'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$package = [System.IO.Compression.ZipFile]::OpenRead((Join-Path $feed "XmlWeave.$version.nupkg"))
try {
    if (-not $package.GetEntry('analyzers/dotnet/cs/XmlWeave.SourceGenerator.dll')) { throw '主包缺少源生成器。' }
    if (-not $package.GetEntry('lib/net10.0/XmlWeave.dll')) { throw '主包缺少运行时。' }
    foreach ($asset in @('README.md', 'icon.png')) {
        $entry = $package.GetEntry($asset)
        if (-not $entry -or $entry.Length -eq 0) { throw "主包缺少有效的 $asset。" }
    }
    $reader = [System.IO.StreamReader]::new($package.GetEntry('XmlWeave.nuspec').Open())
    try { [xml]$nuspec = $reader.ReadToEnd() }
    finally { $reader.Dispose() }
    foreach ($asset in @{ readme = 'README.md'; icon = 'icon.png' }.GetEnumerator()) {
        $metadata = $nuspec.SelectSingleNode("//*[local-name()='$($asset.Key)']")
        if (-not $metadata -or $metadata.InnerText -cne $asset.Value) { throw "主包 $($asset.Key) 元数据不正确。" }
    }
    if ($nuspec.SelectNodes("//*[local-name()='dependency' and (@id='XmlWeave.SourceGenerator' or starts-with(@id, 'Microsoft.CodeAnalysis'))]").Count -ne 0) {
        throw '主包不应声明源生成器或 Roslyn 包依赖。'
    }
}
finally { $package.Dispose() }
$consumerProject = Join-Path $PSScriptRoot 'src\XmlWeave.PackageTests\XmlWeave.PackageTests.csproj'
# 使用隔离包缓存，避免同版本的旧本地包影响验证。
$previousPackages = $env:NUGET_PACKAGES
$dependencyCache = if ($previousPackages) { [IO.Path]::GetFullPath($previousPackages) } else { Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)) '.nuget/packages' }
$configPath = Join-Path $feed ('consumer-' + [Guid]::NewGuid().ToString('N') + '.config')
$escapedFeed = [System.Security.SecurityElement]::Escape($feed)
$config = @"
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$escapedFeed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="XmlWeave" /><package pattern="XmlWeave.SourceGenerator" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@
[IO.File]::WriteAllText($configPath, $config)
try {
    $env:NUGET_PACKAGES = Join-Path $feed ('consumer-cache-' + [Guid]::NewGuid().ToString('N'))
    Invoke-DotNet restore $consumerProject --force --configfile $configPath
    Invoke-DotNet run --project $consumerProject -c Release --no-restore '-p:UseSharedCompilation=false'
    # XmlWeave is now installed from this run's local feed in the isolated primary cache.
    # Framework/ILCompiler packs may reuse the existing dependency cache without selecting an old XmlWeave.
    $fallbackProperty = "-p:RestoreFallbackFolders=$dependencyCache"
    $trimmed = Join-Path $feed 'trimmed'
    Invoke-DotNet publish $consumerProject -c Release -r $Runtime --self-contained true '-p:PublishTrimmed=true' '-p:ILLinkTreatWarningsAsErrors=true' "-p:RestoreConfigFile=$configPath" $fallbackProperty '-p:UseSharedCompilation=false' -o $trimmed
    $exe = Join-Path $trimmed 'XmlWeave.PackageTests'
    if ($Runtime.StartsWith('win-')) { $exe += '.exe' }
    & $exe
    if ($LASTEXITCODE -ne 0) { throw '裁剪验证失败。' }
    if ($Aot) {
        $aotOutput = Join-Path $feed 'aot'
        Invoke-DotNet publish $consumerProject -c Release -r $Runtime --self-contained true '-p:PublishAot=true' '-p:ILLinkTreatWarningsAsErrors=true' '-p:IlcTreatWarningsAsErrors=true' "-p:RestoreConfigFile=$configPath" $fallbackProperty '-p:UseSharedCompilation=false' -o $aotOutput
        $exe = Join-Path $aotOutput 'XmlWeave.PackageTests'
        if ($Runtime.StartsWith('win-')) { $exe += '.exe' }
        & $exe
        if ($LASTEXITCODE -ne 0) { throw 'AOT 验证失败。' }
    }
}
finally {
    $cache = $env:NUGET_PACKAGES
    $env:NUGET_PACKAGES = $previousPackages
    if (Test-Path $configPath) { Remove-Item -LiteralPath $configPath -Force }
    if ($cache -and (Test-Path -LiteralPath $cache)) {
        $resolvedFeed = [IO.Path]::GetFullPath($feed).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
        $resolvedCache = [IO.Path]::GetFullPath($cache)
        if (-not $resolvedCache.StartsWith($resolvedFeed, [StringComparison]::OrdinalIgnoreCase)) { throw '缓存路径超出 artifacts，拒绝删除。' }
        Remove-Item -LiteralPath $resolvedCache -Recurse -Force
    }
}
if ($Benchmarks) {
    Invoke-DotNet run --project (Join-Path $PSScriptRoot 'src\XmlWeave.Benchmarks\XmlWeave.Benchmarks.csproj') -c Release -- --filter '*' --job short --artifacts (Join-Path $feed 'benchmarks')
}
