param([switch]$Apply,[switch]$Undo,[switch]$Admin)
$ErrorActionPreference='Stop'
$program=Join-Path $PSScriptRoot 'Program\iDrop.exe'
$rule='iDrop-WLAN-49182'
$label='iDrop (local Wi-Fi, TCP 49182)'
function Get-IDropQueryRule {
    $results=Get-NetFirewallRule -PolicyStore PersistentStore -DisplayName 'iDrop' -ErrorAction SilentlyContinue
    foreach($entry in $results){
        if($entry.Name -notlike 'TCP Query User{*}*' -or $entry.Direction -ne 'Inbound' -or $entry.Profile -ne 'Public' -or $entry.Action -ne 'Block'){continue}
        if(($entry|Get-NetFirewallApplicationFilter).Program -ne $program){continue}
        if(($entry|Get-NetFirewallPortFilter).Protocol -ne 'TCP'){continue}
        $entry
    }
}
function Get-OurRule {
    $f=Get-NetFirewallRule -Name $rule -PolicyStore PersistentStore -ErrorAction SilentlyContinue
    if($f -and ($f|Get-NetFirewallApplicationFilter).Program -ne $program){throw '同名防火墙规则属于另一个程序，未修改。'}
    $f
}
function Get-Status {
    $entry=Get-OurRule
    if ($entry -and $entry.Enabled -eq 'True' -and $entry.Action -eq 'Allow' -and ($entry | Get-NetFirewallPortFilter).LocalPort -eq 49182 -and !(Get-IDropQueryRule | Where-Object Enabled -eq 'True')){
        Write-Host 'iDrop 局域网规则已开启。请用 iPhone 相机扫码试传。' -ForegroundColor Green
    } else {Write-Host 'iDrop 尚未获得限定的无线局域网访问权限。' -ForegroundColor Yellow}
}
if(!$Apply -and !$Undo){Get-Status;return}
if($Apply -and $Undo){throw '请选择一项操作。'}
if(!$Admin){
    if($Undo){Write-Host '将移除 iDrop 专用接收规则，并恢复由本工具停用的 iDrop 阻止项。'}
    else{
        Write-Host '允许本地子网通过无线网络向 iDrop 发起接收请求。仅 TCP 49182。' -ForegroundColor Cyan
        Write-Host '将停用 Windows 为此程序生成的公用网络 TCP 入站阻止项，不更改 UDP、其他程序或网卡驱动。'
        Write-Host '请只在你信任的网络中使用。'
    }
    $mode=if($Undo){'-Undo'}else{'-Apply'}
    $argsList=@('-NoProfile','-File',('"'+$PSCommandPath+'"'),$mode,'-Admin')
    try{$p=Start-Process -FilePath "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -ArgumentList $argsList -Verb RunAs -WindowStyle Hidden -Wait -PassThru}
    catch{Write-Host '未获得管理员权限。';exit 1}
    if($p.ExitCode -ne 0){Write-Host '规则未完成，请检查是否有管理员或组织策略限制。';exit 2}
    if($Undo){Write-Host '已撤销 iDrop 的接收规则。'}else{Get-Status}
    return
}
if(!([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))){exit 3}
$mark='iDrop-WLAN-49182: original public query block'
$existing=Get-OurRule
if($Undo){
    foreach($entry in Get-IDropQueryRule){
        if($entry.Description -eq $mark -and $entry.Enabled -eq 'False'){Set-NetFirewallRule -Name $entry.Name -Enabled True -Description ''}
    }
    if($existing){Remove-NetFirewallRule -Name $rule}
    exit 0
}
if(!(Test-Path -LiteralPath $program)){exit 5}
$settings=@{Name=$rule;Program=$program;Protocol='TCP';LocalPort=49182;RemoteAddress='LocalSubnet';InterfaceType='Wireless';Profile=@('Private','Public');Direction='Inbound';Action='Allow';EdgeTraversalPolicy='Block';Enabled='True'}
if(!$existing){New-NetFirewallRule @settings -DisplayName $label | Out-Null}
else{Set-NetFirewallRule @settings}
foreach($entry in Get-IDropQueryRule){
    if($entry.Enabled -eq 'True'){Set-NetFirewallRule -Name $entry.Name -Enabled False -Description $mark}
}
exit 0


