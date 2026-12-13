using System;
using System.Threading.Tasks;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Luma;
public sealed class Config
{
    public static bool Testing;
    public static bool Peer;
    public static bool Dual;
    public static string Root => Testing ? Path.Combine(AppContext.BaseDirectory,Peer?"qa-peer":"qa") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"iDrop");
    static string Location => Path.Combine(Root, "preferences.json");
    public static int Port => Testing ? (Peer ? 49184 : 49183) : 49182;
    public string Alias {get;set;} = "";
    public string DisplayName => string.IsNullOrWhiteSpace(Alias)?Environment.MachineName:Alias;
    public string Code => Convert.ToHexString(HMACSHA256.HashData(Key,"device-code"u8.ToArray()))[..6];
    public string Destination {get;set;} = "";
    public bool Shortcut {get;set;} = false;
    public bool Smart {get;set;}
    public string Network {get;set;} = "";
    public string RemoteId {get;set;} = "";
    byte[]? remoteSecret;
    internal byte[] RemoteSecret {
        get{
            if(remoteSecret!=null)return remoteSecret;
            if(RemoteId!="")
                return remoteSecret=ProtectedData.Unprotect(Convert.FromBase64String(RemoteId),null,DataProtectionScope.CurrentUser);
            remoteSecret=RandomNumberGenerator.GetBytes(32);
            RemoteId=Convert.ToBase64String(ProtectedData.Protect(remoteSecret,null,DataProtectionScope.CurrentUser));
            Save();
            return remoteSecret;
        }
    }
    public string LocalName=>"idrop-"+Code.ToLowerInvariant()+".local";
    public string Ssid=>"iDrop-5G-"+Code;
    // The network secret is independent of the browser pairing key.
    [System.Text.Json.Serialization.JsonIgnore] public string WifiPassword {
        get{
            if(string.IsNullOrEmpty(Network)){
                Network=Convert.ToBase64String(ProtectedData.Protect(RandomNumberGenerator.GetBytes(16),null,DataProtectionScope.CurrentUser));
                Save();
            }
            return Convert.ToHexString(ProtectedData.Unprotect(Convert.FromBase64String(Network),null,DataProtectionScope.CurrentUser));
        }
    }
    public string Id {get;set;} = "";
    public string Folder => String.IsNullOrEmpty(Destination) ? DefaultFolder() : Destination;
    static string DefaultFolder(){
        if(Testing)return Path.Combine(Root,"Received");
        var d=Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders","{374DE290-123F-4565-9164-39C4925E467B}",null) as string;
        return Path.Combine(d??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads"),"iDrop");
    }
    [System.Text.Json.Serialization.JsonIgnore] public byte[] Key {get;private set;} = Array.Empty<byte>();
    [System.Text.Json.Serialization.JsonIgnore] public string Secret => Convert.ToHexString(Key).ToLowerInvariant();
    [System.Text.Json.Serialization.JsonIgnore] public string Ticket => Convert.ToHexString(HMACSHA256.HashData(Key,"shortcut"u8.ToArray()))[..44].ToLowerInvariant();
    public void Reset(){
        Network="";RemoteId="";remoteSecret=null;
        Key=RandomNumberGenerator.GetBytes(32);
        Id=Convert.ToBase64String(ProtectedData.Protect(Key,null,DataProtectionScope.CurrentUser));
        Save();
    }
    public void Save(){
        Directory.CreateDirectory(Root);
        File.WriteAllText(Location+".tmp",JsonSerializer.Serialize(this,new JsonSerializerOptions{IgnoreReadOnlyProperties=true}));
        File.Move(Location+".tmp",Location,true);
    }
    public static Config Load(){
        Config? c=null;
        if(File.Exists(Location)) {
            try { c=JsonSerializer.Deserialize<Config>(File.ReadAllText(Location));
                if(c!=null)c.Key=ProtectedData.Unprotect(Convert.FromBase64String(c.Id),null,DataProtectionScope.CurrentUser);
            } catch { c=null; }
        }
        c??=new Config();
        if(c.Key.Length!=32)c.Reset();
        return c;
    }
    const string RunKey=@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run";
    public static bool Startup {
        get=>Registry.GetValue(RunKey,"iDrop",null)!=null;
        set{if(Testing)return; using var k=Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if(value)k.SetValue("iDrop","\""+Environment.ProcessPath+"\" --tray");else k.DeleteValue("iDrop",false);}
    }
    // Only the Windows ICS gateway on an active Wi-Fi Direct interface.
    public static IPAddress? Hotspot(){
        if(Testing)return Dual?IPAddress.Parse("127.0.0.2"):null;
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(n=>n.OperationalStatus==OperationalStatus.Up &&
                n.Description.StartsWith("Microsoft Wi-Fi Direct Virtual Adapter",StringComparison.OrdinalIgnoreCase))
            .SelectMany(n=>n.GetIPProperties().UnicastAddresses)
            .Select(a=>a.Address).FirstOrDefault(a=>a.Equals(IPAddress.Parse("192.168.137.1")));
    }
    public static IPAddress? Address(){
        if(Testing)return null;
        return NetworkInterface.GetAllNetworkInterfaces().Where(n=> n.OperationalStatus==OperationalStatus.Up &&
        (n.NetworkInterfaceType==NetworkInterfaceType.Wireless80211 || n.NetworkInterfaceType==NetworkInterfaceType.Ethernet))
        .OrderByDescending(n=>n.NetworkInterfaceType==NetworkInterfaceType.Wireless80211)
        .Select(n=>n.GetIPProperties()).Where(p=>p.GatewayAddresses.Any(g=>g.Address.AddressFamily==AddressFamily.InterNetwork))
        .SelectMany(p=>p.UnicastAddresses).Select(a=>a.Address).FirstOrDefault(a=>a.AddressFamily==AddressFamily.InterNetwork && Private(a));
    }
    static bool Private(IPAddress a){var b=a.GetAddressBytes();return b[0]==10 || b[0]==192&&b[1]==168 || b[0]==172&&b[1]>=16&&b[1]<=31;}
    public static string SafeName(string? value){
        var name=Path.GetFileName((value??"").Replace('/','\\'));
        name=new string(name.Where(c=>!Path.GetInvalidFileNameChars().Contains(c) && !Char.IsControl(c) && Char.GetUnicodeCategory(c)!=System.Globalization.UnicodeCategory.Format).ToArray()).Trim(' ','.');
        if(name.Length==0)name="iPhone 文件";
        if(Regex.IsMatch(name,@"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])\s*(\.|$)",RegexOptions.IgnoreCase))name="_"+name;
        var ext=Path.GetExtension(name);
        if(ext.Length>20)ext=".bin";
        if(name.Length>145)name=name[..120].TrimEnd(' ','.')+ext;
        if(Regex.IsMatch(name,@"\.(lnk|url|scf|desktop|library-ms|search-ms|searchConnector-ms|settingcontent-ms|exe|msi|scr|com|hta|reg|cmd|bat|vbs|ps1|cpl|pif|js|jse|wsf|application|dll|msc|inf|chm|iso|svg|html?|mht|jar)$",RegexOptions.IgnoreCase))
            name+=".blocked";
        return name;
    }
    public static string Size(long v)=>v switch { <0=>"文件", <1024=>v+" B", <1048576=>$"{v/1024d:0.#} KB", <1073741824=>$"{v/1048576d:0.#} MB", _=>$"{v/1073741824d:0.##} GB"};
}
public sealed class Parcel {
    public string Name="",Type="",Sender="",Saved="",Error="";
    public long Size,Done;
    public int Completed, Window=1, BlockSize=2097152;
    public string Folder="";
    public record Entry(string Name,long Size);
    public Entry[] Files=[];
    public bool Multiple=>Files.Length>1;
    public string Summary="";
    public string Caption=>Multiple?Summary:Name;
    public static string Describe(Entry[] files){
        int photos=files.Count(f=>KindOf(f.Name)=="照片");
        int videos=files.Count(f=>KindOf(f.Name)=="视频");
        if(photos==files.Length)return $"{photos} 张照片";
        if(videos==files.Length)return $"{videos} 个视频";
        if(photos+videos==files.Length)return $"{photos} 张照片、{videos} 个视频";
        return $"{files.Length} 个文件";
    }
    public byte[]? Image;
    internal string Proof="",Route="";
    public bool Web;
    public readonly TaskCompletionSource<bool> Decision=new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly System.Threading.CancellationTokenSource Cancel=new();
    public readonly System.Diagnostics.Stopwatch Watch=new();
    public long Reported;
    public bool Finished;
    public string Kind=>KindOf(Name);
    static string KindOf(string name)=>Path.GetExtension(name).ToLowerInvariant() switch{
        ".png" or ".jpg" or ".jpeg" or ".heic" or ".heif" or ".gif" or ".tif" or ".webp" or ".dng" or ".avif"=>"照片",
        ".mp4" or ".mov" or ".m4v" or ".mkv" or ".webm"=>"视频", ".mp3" or ".m4a" or ".aac" or ".wav"=>"音频",_=>"文件"};
}

