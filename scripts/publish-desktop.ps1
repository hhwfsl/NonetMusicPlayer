param([string]$Configuration = "Release", [ValidateSet('windows','macos','linux')][string[]]$Platforms = @("windows", "macos", "linux"), [ValidateSet('win-x64','win-x86','win-arm64','osx-x64','linux-x64','linux-arm64')][string[]]$Rids = @(), [switch]$SkipInstaller, [switch]$CleanOnly)
$ErrorActionPreference = "Stop"
# 普通 Windows 发布必须同步安装器；纯 ZIP 专项构建仍允许显式跳过。
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repositoryRoot "src/NonetMusicPlayer.Desktop/NonetMusicPlayer.Desktop.csproj"
$desktopPublishRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot "publish/desktop"))
$artifactRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot "artifacts"))
$env:NUGET_PACKAGES = Join-Path $repositoryRoot ".packages"
$version = ([xml](Get-Content -Raw -LiteralPath $projectPath)).Project.PropertyGroup.Version
$timestamp = Get-Date -Format "yyyyMMdd-HHmmss"
$newline = [Environment]::NewLine
$targets = @(
    @{ Name = "windows"; Rid = "win-x64"; Folder = "windows" },
    @{ Name = "windows"; Rid = "win-x86"; Folder = "windows-x86" },
    @{ Name = "windows"; Rid = "win-arm64"; Folder = "windows-arm64" },
    @{ Name = "macos"; Rid = "osx-x64"; Folder = "macos" },
    @{ Name = "linux"; Rid = "linux-x64"; Folder = "linux" },
    @{ Name = "linux"; Rid = "linux-arm64"; Folder = "linux-arm64" }
) | Where-Object { $_.Name -in $Platforms -and ($Rids.Count -eq 0 -or $_.Rid -in $Rids) }
if (-not $targets) { throw '没有匹配的桌面发布目标。' }
if ($targets.Name -contains 'windows') {
    if ($SkipInstaller -and -not $CleanOnly) { throw 'Windows 发布不能跳过安装器。仅生成独立 ZIP 时使用 -CleanOnly -SkipInstaller。' }
    if (-not $SkipInstaller) { & (Join-Path $PSScriptRoot 'build-windows-installer.ps1') -CheckCompilerOnly }
}
function Assert-ChildPath([string]$Candidate, [string]$Parent) {
    $resolved = [IO.Path]::GetFullPath($Candidate)
    $prefix = [IO.Path]::GetFullPath($Parent).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    if (-not $resolved.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw "Unsafe path: $resolved" }
    return $resolved
}
function Write-MacIcon([string]$Destination) {
    # Native images are generated from assets/icons/app-icon-source.png by IconBuilder.
    $chunks = [Collections.Generic.List[byte[]]]::new()
    foreach ($entry in @(@{Size=256; Type='ic08'}, @{Size=512; Type='ic09'}, @{Size=1024; Type='ic10'})) {
        $pngPath = Join-Path $repositoryRoot "assets/icons/native/app-icon-$($entry.Size).png"
        if (-not (Test-Path -LiteralPath $pngPath)) { throw "Missing generated icon representation: $pngPath" }
        $png = [IO.File]::ReadAllBytes($pngPath)
        $chunkSize = [BitConverter]::GetBytes([int]($png.Length + 8)); [Array]::Reverse($chunkSize)
        $chunks.Add([byte[]]([Text.Encoding]::ASCII.GetBytes($entry.Type) + $chunkSize + $png))
    }
    $length = 8; foreach ($chunk in $chunks) { $length += $chunk.Length }
    $totalSize = [BitConverter]::GetBytes([int]$length); [Array]::Reverse($totalSize)
    $stream = [IO.MemoryStream]::new()
    try {
        $magic = [Text.Encoding]::ASCII.GetBytes("icns"); $stream.Write($magic, 0, $magic.Length); $stream.Write($totalSize, 0, $totalSize.Length)
        foreach ($chunk in $chunks) { $stream.Write($chunk, 0, $chunk.Length) }
        [IO.File]::WriteAllBytes($Destination, $stream.ToArray())
    } finally { $stream.Dispose() }
}
foreach ($target in $targets) {
    $stage = Assert-ChildPath (Join-Path $artifactRoot ("publish-stage-" + $target.Rid + "-" + $timestamp)) $artifactRoot
    $binary = Join-Path $stage "binary"
    # 串行 MSBuild 节点与独立编译器避免受限环境中的命名管道竞争，六个 RID 仍逐一验证。
    dotnet restore $projectPath --configfile (Join-Path $repositoryRoot "NuGet.Config") -r $target.Rid --disable-parallel -m:1 -p:BuildInParallel=false
    if ($LASTEXITCODE -ne 0) { throw "Restore failed for $($target.Rid)" }
    dotnet publish $projectPath -c $Configuration -r $target.Rid --no-restore --self-contained true -o $binary -p:PublishSingleFile=true -p:PublishTrimmed=true -p:TrimMode=partial -p:DebugType=None -p:DebugSymbols=false -p:EnableCompressionInSingleFile=true -m:1 -p:UseSharedCompilation=false -p:BuildInParallel=false
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $($target.Rid); old package preserved." }
    & (Join-Path $PSScriptRoot 'build-crash-handler.ps1') -Rids @($target.Rid)
    $crashName = if ($target.Name -eq 'windows') { 'NonetCrashHandler.exe' } else { 'NonetCrashHandler' }
    Copy-Item -LiteralPath (Join-Path $artifactRoot "native/NonetCrashHandler/$($target.Rid)/$crashName") -Destination (Join-Path $binary $crashName)
    Get-ChildItem -LiteralPath $binary -File | Where-Object { $_.Name -match '\.(pdb|xml|deps\.json|runtimeconfig\.dev\.json)$' } | Remove-Item -Force
    if ($target.Name -eq "windows") {
        # Program selects software-only drawing on Windows, so the ANGLE binary is unused.
        $unusedAngle = Assert-ChildPath (Join-Path $binary "av_libglesv2.dll") $stage
        if (Test-Path -LiteralPath $unusedAngle) { Remove-Item -LiteralPath $unusedAngle -Force }
    }
    # 架构错配不能留给用户启动时才发现；检查主程序和必要原生依赖的二进制头。
    & (Join-Path $PSScriptRoot 'verify-native-architecture.ps1') -Directory $binary -Rid $target.Rid
    $package = Join-Path $stage "package"
    [IO.Directory]::CreateDirectory($package) | Out-Null
    $runtime = Get-ChildItem -LiteralPath (Join-Path $env:NUGET_PACKAGES ("microsoft.netcore.app.runtime." + $target.Rid)) -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    $notices = @(
        "NonetMusicPlayer $version", "Third-party dependencies and source / license information", "",
        "Avalonia 12.1.1: https://github.com/AvaloniaUI/Avalonia",
        "CommunityToolkit.Mvvm 8.4.2: https://github.com/CommunityToolkit/dotnet",
        "SoundFlow 1.4.1 / FFmpeg adapter 1.4.0: https://github.com/LSXPrime/SoundFlow",
        "TagLibSharp 2.3.0: https://github.com/mono/taglib-sharp/tree/TaglibSharp-2.3.0.0",
        "Microsoft.Data.Sqlite 10.0.12: https://github.com/dotnet/efcore; SQLitePCLRaw 2.1.12: https://github.com/ericsink/SQLitePCL.raw; SQLite: https://www.sqlite.org/",
        "FFmpeg sources and build scripts: https://github.com/LSXPrime/SoundFlow/tree/c9bcf73512048181f25cb64cd824f4a406f0f96c",
        "TagLibSharp.dll and FFmpeg native libraries are deliberately external and replaceable. No modifications to these libraries are made by this project.", ""
    ) -join $newline
    foreach ($license in Get-ChildItem -LiteralPath (Join-Path $repositoryRoot "docs/licenses") -File | Sort-Object Name) {
        $notices += $newline + "===== $($license.Name) =====" + $newline + (Get-Content -Raw -LiteralPath $license.FullName)
    }
    foreach ($name in @("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT")) {
        $path = Join-Path $runtime.FullName $name
        if (Test-Path -LiteralPath $path) { $notices += $newline + "===== .NET $name =====" + $newline + (Get-Content -Raw -LiteralPath $path) }
    }
    if ($target.Name -eq "macos") {
        $bundle = Join-Path $package "Nonet.app/Contents"
        $macos = Join-Path $bundle "MacOS"; $resources = Join-Path $bundle "Resources"
        [IO.Directory]::CreateDirectory($macos) | Out-Null
        [IO.Directory]::CreateDirectory($resources) | Out-Null
        Get-ChildItem -LiteralPath $binary | Move-Item -Destination $macos
        # 应用包使用三段纯数字版本，内部构建号延续原有的千位编号。
        $macVersion = [version]($version.Split('-')[0])
        $buildNumber = $macVersion.Major * 1000000 + $macVersion.Minor * 1000 + $macVersion.Build
        $info = [IO.File]::ReadAllText((Join-Path $repositoryRoot 'scripts/macos/Info.plist'))
        [IO.File]::WriteAllText((Join-Path $bundle 'Info.plist'), $info.Replace('@VERSION@', $macVersion.ToString()).Replace('@BUILD@', [string]$buildNumber), [Text.UTF8Encoding]::new($false))
        Write-MacIcon (Join-Path $resources "app.icns")
        [IO.File]::WriteAllText((Join-Path $resources "THIRD_PARTY_NOTICES.txt"), $notices, [Text.UTF8Encoding]::new($false))
    } else {
        Get-ChildItem -LiteralPath $binary | Move-Item -Destination $package
        [IO.File]::WriteAllText((Join-Path $package "THIRD_PARTY_NOTICES.txt"), $notices, [Text.UTF8Encoding]::new($false))
    }
    # Offline manuals are opened by the native in-app viewer, without a browser dependency.
    $manualDestination = if ($target.Name -eq "macos") { $macos } else { $package }
    foreach ($language in @("zh-CN", "en-US", "ja-JP")) {
        Copy-Item -LiteralPath (Join-Path $repositoryRoot "docs/UserManual.$language.md") -Destination $manualDestination
    }
    foreach ($document in @('COMMANDS.md','CLI_DESKTOP_PARITY.md')) { Copy-Item -LiteralPath (Join-Path $repositoryRoot ('docs/' + $document)) -Destination $manualDestination }
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'LICENSE') -Destination (Join-Path $manualDestination 'LICENSE')
    # 在复制用户数据之前构建 Release 更新资产；绝不将便携数据或引导配置打进更新包。
    if ($CleanOnly) {
        # 独立输出干净 ZIP；既不读取现有发布目录，也不复制或覆盖用户数据。
        & (Join-Path $PSScriptRoot 'package-desktop-update.ps1') -PackageDirectory $package -Rid $target.Rid -Version $version -OutputDirectory (Join-Path $desktopPublishRoot 'archives')
        if ($target.Name -eq 'windows' -and -not $SkipInstaller) { & (Join-Path $PSScriptRoot 'build-windows-installer.ps1') -PackageDirectory $package -Version $version -Architecture $target.Rid.Substring(4) }
        Write-Host "Clean staging retained: $package"
        continue
    }
    & (Join-Path $PSScriptRoot 'package-desktop-update.ps1') -PackageDirectory $package -Rid $target.Rid -Version $version -OutputDirectory (Join-Path $desktopPublishRoot 'archives')
    $output = Assert-ChildPath (Join-Path $desktopPublishRoot $target.Folder) $desktopPublishRoot
    [IO.Directory]::CreateDirectory($desktopPublishRoot) | Out-Null
    if (Test-Path -LiteralPath $output) {
        $outputPrefix = [IO.Path]::GetFullPath($output).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
        if (Get-Process | Where-Object { $_.Path -and $_.Path.StartsWith($outputPrefix, [StringComparison]::OrdinalIgnoreCase) }) { throw "Close running applications in $output before replacing the test package; old package preserved." }
        # Preserve portable state; retain the complete previous package as a recoverable copy.
        $portableSource = if ($target.Name -eq "macos") { Join-Path $output "Nonet.app/Contents/MacOS" } else { $output }
        if ($target.Name -eq 'macos' -and -not (Test-Path -LiteralPath $portableSource)) {
            # 更名之前的应用包也需要参与数据保留，不能只识别新包名。
            $oldBundles = @(Get-ChildItem -LiteralPath $output -Directory -Filter '*.app')
            if ($oldBundles.Count -ne 1) { throw 'Cannot uniquely identify previous macOS bundle; old package preserved.' }
            $portableSource = Join-Path $oldBundles[0].FullName 'Contents/MacOS'
        }
        $portableDestination = if ($target.Name -eq "macos") { Join-Path $package "Nonet.app/Contents/MacOS" } else { $package }
        # 升级旧品牌便携版时也保留原引导配置，防止自定义数据目录失联。
        foreach ($dataName in @("Data", "Nonet.bootstrap.json", "LittleMusicPlayer.bootstrap.json")) {
            $portableData = Join-Path $portableSource $dataName
            if (Test-Path -LiteralPath $portableData) { Copy-Item -LiteralPath $portableData -Destination (Join-Path $portableDestination $dataName) -Recurse }
        }
        $bootstrap = @('Nonet.bootstrap.json','LittleMusicPlayer.bootstrap.json') | ForEach-Object { Join-Path $portableSource $_ } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
        if ($bootstrap) {
            try {
                $portableConfig = Get-Content -Raw -LiteralPath $bootstrap | ConvertFrom-Json
                foreach ($configuredData in @($portableConfig.dataDirectory, $portableConfig.backupDirectory)) {
                    if ([string]::IsNullOrWhiteSpace($configuredData)) { continue }
                    $configuredSource = [IO.Path]::GetFullPath($(if ([IO.Path]::IsPathRooted($configuredData)) { $configuredData } else { Join-Path $portableSource $configuredData }))
                    $outputPrefix = [IO.Path]::GetFullPath($output).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
                    if (-not $configuredSource.StartsWith($outputPrefix, [StringComparison]::OrdinalIgnoreCase) -or -not (Test-Path -LiteralPath $configuredSource)) { continue }
                    # The validated prefix allows a relative path on both Windows
                    # PowerShell 5.1 (.NET Framework) and PowerShell 7.
                    $portablePrefix = [IO.Path]::GetFullPath($portableSource).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
                    $configuredDestination = if ($configuredSource.StartsWith($portablePrefix, [StringComparison]::OrdinalIgnoreCase)) {
                        Assert-ChildPath (Join-Path $portableDestination $configuredSource.Substring($portablePrefix.Length)) $package
                    } else { Assert-ChildPath (Join-Path $package $configuredSource.Substring($outputPrefix.Length)) $package }
                    if (-not (Test-Path -LiteralPath $configuredDestination)) { [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($configuredDestination)) | Out-Null; Copy-Item -LiteralPath $configuredSource -Destination $configuredDestination -Recurse }
                }
            } catch { throw "Portable data preservation failed; previous package is unchanged: $($_.Exception.Message)" }
        }
        $backup = Assert-ChildPath (Join-Path $artifactRoot ("releases/previous-" + $timestamp + "/" + $target.Folder)) $artifactRoot
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($backup)) | Out-Null
        Move-Item -LiteralPath $output -Destination $backup
    }
    Move-Item -LiteralPath $package -Destination $output
    Remove-Item -LiteralPath $stage -Recurse -Force
    $files = Get-ChildItem -LiteralPath $output -File -Recurse
    $size = ($files | Measure-Object Length -Sum).Sum
    Write-Host "$($target.Name): $($files.Count) required files, $([math]::Round($size / 1MB, 2)) MiB"
    # Windows 发布完成即同步安装器，避免后续其他平台失败导致安装器版本滞后。
    if ($target.Name -eq 'windows') { & (Join-Path $PSScriptRoot 'build-windows-installer.ps1') -PackageDirectory $output -Version $version -Architecture $target.Rid.Substring(4) }
}
Write-Host "Release $version available in $desktopPublishRoot"

