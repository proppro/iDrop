using System;
using System.Threading.Tasks;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace Luma;

// Only session overrides. Never edit the user's saved Windows hotspot or
// replace a session started by another application.
internal sealed class SmartHotspot(Config config) {
    NetworkOperatorTetheringManager? owned;
    string ssid="";
    DateTime attempted, offline;
    public bool Busy {get;private set;}
    public string Problem {get;private set;}="";
    public bool Active {
        get{
            try{
                return owned!=null && owned.TetheringOperationalState==TetheringOperationalState.On &&
                    owned.GetCurrentAccessPointConfiguration().Ssid==ssid;
            }catch{return false;}
        }
    }
    static ConnectionProfile? Uplink(){
        var profile=NetworkInformation.GetInternetConnectionProfile();
        return profile!=null && (profile.IsWlanConnectionProfile || profile.NetworkAdapter?.IanaInterfaceType==6)
            && profile.GetNetworkConnectivityLevel()==NetworkConnectivityLevel.InternetAccess?profile:null;
    }
    public async Task Ensure(bool manual=false){
        if(Config.Testing || !config.Smart || Busy || Active)return;
        if(!manual && DateTime.UtcNow-attempted<TimeSpan.FromSeconds(45))return;
        attempted=DateTime.UtcNow;
        Busy=true;
        Problem="";
        try{
            if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,26100)){
                Problem="当前系统请使用 Windows 移动热点";return;
            }
            var profile=Uplink();
            if(profile==null){Problem="等待电脑恢复联网";return;}
            var manager=NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
            if(manager.TetheringOperationalState!=TetheringOperationalState.Off){
                if(manager.TetheringOperationalState==TetheringOperationalState.On){
                    var current=manager.GetCurrentAccessPointConfiguration();
                    if(current.Ssid==config.Ssid && current.Passphrase==config.WifiPassword){
                        owned=manager;ssid=config.Ssid;offline=default;return;
                    }
                }
                Problem="正在使用已有的 Windows 热点";return;
            }
            if(!manager.GetCurrentAccessPointConfiguration().IsBandSupported(TetheringWiFiBand.FiveGigahertz)){
                Problem="当前网卡无法开启 5 GHz 热点";return;
            }
            var session=new NetworkOperatorTetheringSessionAccessPointConfiguration{
                Ssid=config.Ssid, Passphrase=config.WifiPassword,
                Band=TetheringWiFiBand.FiveGigahertz, AuthenticationKind=TetheringWiFiAuthenticationKind.Wpa2
            };
            var result=await manager.StartTetheringAsync(session);
            if(result.Status!=TetheringOperationStatus.Success){Problem="热点未能开启，普通传输仍可用";return;}
            ssid=session.Ssid;
            owned=manager;
            offline=default;
        }catch{Problem="无法启动热点，可继续使用普通网络";}
        finally{Busy=false;}
    }
    public async Task CheckInternet(){
        if(Busy || !Active)return;
        try{
            if(Uplink()!=null){offline=default;return;}
            if(offline==default)offline=DateTime.UtcNow;
            if(DateTime.UtcNow-offline>=TimeSpan.FromSeconds(20)){
                await Stop();
                Problem="上网连接中断，已暂停热点";
            }
        }catch{ /* Do not disconnect on a transient query failure. */ }
    }
    public async Task Stop(){
        if(Busy || !Active)return;
        Busy=true;
        try{
            var result=await owned!.StopTetheringAsync();
            if(result.Status==TetheringOperationStatus.Success){owned=null;Problem="";}
            else Problem="请在 Windows 设置中关闭热点";
        }catch{Problem="请在 Windows 设置中关闭热点";}
        finally{Busy=false;}
    }
}
