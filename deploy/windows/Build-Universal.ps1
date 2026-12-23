#requires -Version 7
[CmdletBinding()]
param(
    [ValidateSet('Client','Server','All')] [string] $Target = 'Server',
    [ValidatePattern('^\d+\.\d+\.\d+$')] [string] $Version = '0.2.30',
    [string] $InnoCompiler,
    [string] $PostgreSqlInstaller,
    [string] $DocumentTools,
    [string] $SevenZip,
    [string] $OutputDirectory
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$build = Join-Path $repo '.build'
$cache = Join-Path $build 'installer-tools'
if (!$DocumentTools -and (Test-Path -LiteralPath (Join-Path $cache 'DocumentTools\THIRD-PARTY.txt'))) {
    $DocumentTools = Join-Path $cache 'DocumentTools'
}
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo "temp\dist\universal-usb\$Version" }
if (!$InnoCompiler) {
    $InnoCompiler = @((Join-Path $build 'inno\ISCC.exe'), (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')) |
        Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if (!$InnoCompiler) { throw '请安装 Inno Setup 6 或用 -InnoCompiler 指定 ISCC.exe。' }
if ($Target -ne 'Client' -and !$PostgreSqlInstaller) {
    $PostgreSqlInstaller = Join-Path $cache 'postgresql-17.12.exe'
    if (!(Test-Path -LiteralPath $PostgreSqlInstaller)) {
        New-Item -ItemType Directory -Force -Path $cache | Out-Null
        Invoke-WebRequest 'https://get.enterprisedb.com/postgresql/postgresql-17.12-3-windows-x64.exe' -OutFile "$PostgreSqlInstaller.part"
        Move-Item -LiteralPath "$PostgreSqlInstaller.part" -Destination $PostgreSqlInstaller
    }
}

# 每次发布使用独立目录，避免上一次的二进制文件进入新安装包。
$work = Join-Path $build ("universal-" + [guid]::NewGuid().ToString('N'))
$payload = Join-Path $work 'payload'
$projects = [ordered]@{ DesktopClient='desktop'; StationService='station' }
if ($Target -ne 'Client') { $projects.Server = 'server' }
$previousBrowserPath = $env:PLAYWRIGHT_BROWSERS_PATH
try {
    foreach ($name in $projects.Keys) {
        $project = Join-Path $repo "src\$name\$name.csproj"
        $destination = Join-Path $payload $projects[$name]
        & dotnet publish $project -c Release -r win-x64 --self-contained true -p:Version=$Version -o $destination
        if ($LASTEXITCODE) { throw "$name 发布失败。" }
    }
    if ($Target -ne 'Client') {
        $tools = Join-Path $payload 'server\Tools'
        if ($DocumentTools) {
            Copy-Item -LiteralPath $DocumentTools -Destination $tools -Recurse
        } else {
            $options = @{ Destination=$tools }
            if ($SevenZip) { $options.SevenZip = $SevenZip }
            & (Join-Path $PSScriptRoot 'Stage-DocumentTools.ps1') @options
        }
        $env:PLAYWRIGHT_BROWSERS_PATH = Join-Path $tools 'Browser'
        if (!(Test-Path -LiteralPath $env:PLAYWRIGHT_BROWSERS_PATH)) {
            & pwsh -NoProfile -File (Join-Path $payload 'server\playwright.ps1') install chromium --only-shell
            if ($LASTEXITCODE) { throw '网页渲染组件下载失败。' }
        }
    }
    $installer = @{
        Target = $Target
        Version = $Version
        InnoCompiler = $InnoCompiler
        PublishedPayload = $payload
        PostgreSqlInstaller = $PostgreSqlInstaller
        OutputDirectory = $OutputDirectory
    }
    & (Join-Path $PSScriptRoot 'New-WindowsInstaller.ps1') @installer
} finally {
    $env:PLAYWRIGHT_BROWSERS_PATH = $previousBrowserPath
    if (Test-Path -LiteralPath $work) {
        $resolved = (Resolve-Path -LiteralPath $work).Path
        if ((Split-Path -Parent $resolved) -eq $build -and (Split-Path -Leaf $resolved) -match '^universal-[0-9a-f]{32}$') {
            Remove-Item -LiteralPath $resolved -Force -Recurse
        }
    }
}
