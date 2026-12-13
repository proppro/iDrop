#requires -Version 7.0
param(
    [string]$Output = (Join-Path $PSScriptRoot '..\artifacts'),
    [string]$Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$project = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$csproj = Join-Path $project 'iDrop.csproj'
$version = ([xml](Get-Content -LiteralPath $csproj -Raw)).Project.PropertyGroup.Version
$name = "iDrop-$version-compact-win-x64"
$directory = [IO.Directory]::CreateDirectory($Output).FullName
$zip = Join-Path $directory "$name.zip"
if (Test-Path -LiteralPath $zip) { throw "Already exists: $zip" }

# Publish to a fresh directory so previous self-contained builds, credentials
# and test material can never be picked up by the archive.
$stage = Join-Path $directory ([Guid]::NewGuid().ToString('N'))
$package = Join-Path $stage $name
$program = Join-Path $package 'Program'
$licenses = Join-Path $package 'Licenses'
$null = [IO.Directory]::CreateDirectory($licenses)
try {
    & $Dotnet publish $csproj -c Release -r win-x64 --no-self-contained -o $program
    if ($LASTEXITCODE) { throw 'Publish failed' }
    $expected = 'pair-origin.txt','iDrop.dll','iDrop.exe','iDrop.deps.json','iDrop.runtimeconfig.json','QRCoder.dll','Microsoft.Windows.SDK.NET.dll','WinRT.Runtime.dll','WebView2Loader.dll'
    foreach ($part in 'Core','WinForms','Wpf'){foreach($ext in 'dll','xml'){$expected+="Microsoft.Web.WebView2.$part.$ext"}}
    if (Compare-Object $expected (Get-ChildItem -LiteralPath $program -Force).Name) {
        throw 'Check compact build contents before packaging'
    }
    foreach ($file in 'LocalAccess.ps1','允许局域网接收.cmd','撤销局域网接收.cmd') {
        Copy-Item -LiteralPath (Join-Path $project $file) -Destination $package
    }
    foreach ($file in 'QRCoder-LICENSE.txt','ciphers-LICENSE.txt','jsqr-LICENSE.txt') {
        Copy-Item -LiteralPath (Join-Path $project $file) -Destination $licenses
    }
    $sdk = (Get-Command $Dotnet -CommandType Application).Source
    foreach ($file in 'LICENSE.txt','ThirdPartyNotices.txt') {
        Copy-Item -LiteralPath (Join-Path (Split-Path $sdk) $file) -Destination $licenses
    }
    $wv=([xml](Get-Content $csproj -Raw)).Project.ItemGroup.PackageReference | Where-Object Include -eq 'Microsoft.Web.WebView2'
    $cache=if($env:NUGET_PACKAGES){$env:NUGET_PACKAGES}else{Join-Path $HOME '.nuget\packages'}
    foreach($doc in 'LICENSE.txt','NOTICE.txt'){
        Copy-Item -LiteralPath "$cache\microsoft.web.webview2\$($wv.Version)\$doc" -Destination "$licenses\WebView2-$doc"
    }
    $guide = @"
iDrop v$version 精简包 · Windows x64

此包不含运行库。需要 x64 版 .NET 8 桌面运行时和 ASP.NET Core 8 运行时。
若电脑没有这两项运行库，请使用自带运行库的完整免安装包。
请解压到独立文件夹，不要覆盖完整免安装版。

完整解压后运行 Program\iDrop.exe，跨网配对支持蜂窝网络，局域网模式可从托盘菜单切换。
用 iPhone 相机扫描电脑上的二维码，核对电脑名称和设备码，点「选择并发送」。
在电脑上确认接收。需要切换目标时，点手机页面里的电脑名称。
请勿转发二维码或配对链接。快捷指令使用明文 HTTP，仅在可信网络开启。
若手机无法连接，可运行「允许局域网接收.cmd」并确认系统提示。
移动安装位置前请在原目录运行「撤销局域网接收.cmd」。
"@
    Set-Content -LiteralPath (Join-Path $package '使用说明.txt') -Value $guide -Encoding utf8BOM
    $tempZip = Join-Path $stage 'package.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($package,$tempZip,[IO.Compression.CompressionLevel]::Optimal,$true)
    [IO.File]::Move($tempZip,$zip)
    Get-FileHash -LiteralPath $zip
} finally {
    if ((Split-Path $stage -Parent) -eq $directory -and (Split-Path $stage -Leaf) -match '^[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
