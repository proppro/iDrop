using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using QRCoder;
using Forms=System.Windows.Forms;
using Color=System.Windows.Media.Color;
namespace Luma;
static class Entry {
    static EventWaitHandle? show;
    [STAThread]
    static void Main(string[] args){
#if DEBUG
        Config.Testing=args.Contains("--qa");
        Config.Dual=Config.Testing && args.Contains("--dual");
        Config.Peer=Config.Testing && args.Contains("--peer");
#endif
        var suffix=Config.Testing?(Config.Peer?".Peer":".Test"):"";
        using var mutex=new Mutex(true,@"Local\iDrop.Single"+suffix,out bool first);
        show=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\iDrop.Open"+suffix);
        if(!first){show.Set();return;}
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.DispatcherUnhandledException+=(o,e)=>{File.AppendAllText(Path.Combine(Config.Root,"error.log"),DateTime.Now+" "+e.Exception.GetType().Name+" "+e.Exception.StackTrace+"\n");e.Handled=true;};
        try{
            var window=new MainWindow(args);app.MainWindow=window;
            ThreadPool.RegisterWaitForSingleObject(show,(_,__)=>app.Dispatcher.BeginInvoke(window.Reveal),null,-1,false);
            app.Run();
        }catch(Exception e){Directory.CreateDirectory(Config.Root);File.WriteAllText(Path.Combine(Config.Root,"startup-error.txt"),e.ToString());MessageBox.Show("启动失败，请检查本地配置或端口。\n"+e.Message,"iDrop");}
    }
}
public partial class MainWindow:Window {
    public static MainWindow Instance=null!;
    readonly Forms.NotifyIcon tray;
    readonly Config config;
    readonly Receiver service;
    readonly SmartHotspot smart;
    readonly RemoteAccess remote;
    readonly Forms.ToolStripMenuItem remoteItem,stopTrial;
    bool showingWifi,showingRemote;
    string PairingLink=>showingRemote && remote.Available?remote.Link:service.Link;
    string currentQr="";
    Forms.ToolStripMenuItem ipItem=null!;
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromSeconds(5)};
    Notice? banner;
    bool exiting,restarting,online;
    DateTime last;
    readonly string[] flags;
    Forms.ToolStripMenuItem pauseItem,hotspotItem;
    public static BitmapSource LogoArt=null!;
    public MainWindow(string[] args){
        Instance=this;flags=args;
        config=Config.Load();
        if(Config.Testing)config.Shortcut=true;
        if(!Config.Testing && args.Contains("--enable-smart")){config.Smart=true;config.Save();}
        smart=new SmartHotspot(config);
        service=new Receiver(config,p=>Dispatcher.BeginInvoke(()=>ShowParcel(p)));
        remote=new RemoteAccess(config,service,this);
        service.Remote=remote;
        service.Paired=()=>Dispatcher.BeginInvoke(async ()=>{
            last=DateTime.Now;
            if(!showingWifi)Refresh();
            await PrepareHotspot();
        });
        InitializeComponent();
        Resources[typeof(Button)]=Resources["button"];
        LogoArt=Logo();Brand.Source=Icon=LogoArt;
        UpdateName();
        SmartSwitch.IsChecked=config.Smart;
        StartLogin.IsChecked=Config.Startup;Shortcut.IsChecked=config.Shortcut;
        FolderName.Text=config.Folder;
        var menu=new Forms.ContextMenuStrip();
        menu.Items.Add("打开 iDrop",null,(_,_)=>Reveal());
        remoteItem=(Forms.ToolStripMenuItem)menu.Items.Add("跨网配对",null,(_,_)=>{
            showingRemote=!showingRemote;showingWifi=false;
            Reveal();SetView(false);Refresh(true);
        });
        stopTrial=(Forms.ToolStripMenuItem)menu.Items.Add("临时跨网配对",null,async (_,_)=>{
            if(service.Current!=null){MessageBox.Show("请先完成或取消当前传输。","iDrop");return;}
            if(trialRetry!=null){trialRetry.Cancel();return;}
            if(remote.Temporary)remote.EndTrial();
            else if(MessageBox.Show("将使用 Cloudflare 创建两小时的公网入口。文件传输前会加密，流量可能经过中转。请勿分享配对码。","开启临时跨网配对？",MessageBoxButton.OKCancel,MessageBoxImage.Question)==MessageBoxResult.OK){
                await BeginTrial();
                if(!exiting){Reveal();SetView(false);}
            }
            Refresh(true);
        });
        remoteItem.Visible=stopTrial.Visible=false;
        ipItem=(Forms.ToolStripMenuItem)menu.Items.Add("用 IP 地址配对",null,(_,_)=>{
            showingRemote=showingWifi=false;
            service.UseIp=!service.UseIp;
            service.UseHotspot=false;
            Refresh(true);Reveal();SetView(false);
        });
        ipItem.Visible=false;
        hotspotItem=(Forms.ToolStripMenuItem)menu.Items.Add("热点配对",null,(_,_)=>{
            showingRemote=showingWifi=false;service.UseIp=false;
            service.UseHotspot=!service.UseHotspot;
            Refresh(true);Reveal();SetView(false);
        });
        hotspotItem.Visible=false;
        menu.Items.Add("接收文件夹",null,(_,_)=>OpenFolder());
        menu.Items.Add("预览接收弹窗",null,(_,_)=>Demo(this,new RoutedEventArgs()));
        menu.Items.Add("设置",null,(_,_)=>{Reveal();SetView(true);});
        menu.Items.Add(new Forms.ToolStripSeparator());
        pauseItem=(Forms.ToolStripMenuItem)menu.Items.Add("暂停接收",null,(_,_)=>Pause(this,new RoutedEventArgs()));
        menu.Items.Add("退出",null,async (_,_)=>await Exit());
        tray=new Forms.NotifyIcon{Icon=TrayIcon(),Text="iDrop",ContextMenuStrip=menu,Visible=true};
        tray.MouseClick+=(_,e)=>{if(e.Button==Forms.MouseButtons.Left)Reveal();};
        Closing+=(_,e)=>{if(!exiting){e.Cancel=true;Hide();}};
        Application.Current.Exit+=(_,_)=>{tray.Visible=false;tray.Dispose();};
        Dispatcher.BeginInvoke(async ()=>{
            if(!flags.Contains("--tray"))Reveal();
            await Listen();
            if(Config.Testing) File.WriteAllText(Path.Combine(Config.Root,"local-test-link"),service.Link);
            if(!Config.Peer||Config.Testing&&flags.Contains("--pair-local"))_=PrepareRemote();
            _=PrepareHotspot();
            timer.Tick+=async (_,_)=>{
                if(exiting||restarting)return;
                if(service.Current==null)await smart.CheckInternet();
                if(exiting)return;
                if(!exiting&&!restarting && service.Current==null && (!online||!Equals(service.Address,Config.Address())||!Equals(service.Hotspot,Config.Hotspot())))await Listen();
                else if(online)Refresh();
            };timer.Start();
            if(flags.Contains("--demo"))Demo(this,new RoutedEventArgs());
            if(Config.Testing && flags.Contains("--capture"))await CaptureAll();
        });
    }
    async Task PrepareRemote(){
        try{
            await remote.Start();
            if(Config.Testing)File.WriteAllText(Path.Combine(Config.Root,"remote-test-link"),remote.Link);
            if(!Config.Testing && !remote.Shared && flags.Contains("--quick")){
                var value=flags.FirstOrDefault(s=>s.StartsWith("--until="));
                if(value==null)await BeginTrial();
                else if(long.TryParse(value[8..],out var deadline) && deadline>DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                    await BeginTrial(DateTimeOffset.FromUnixTimeSeconds(deadline));
            }
            showingRemote=remote.Available;
            Refresh(true);
            if(!Config.Testing && flags.Contains("--relay-check"))_=remote.CheckRelay();
        }catch(Exception e){
            Directory.CreateDirectory(Config.Root);
            File.WriteAllText(Path.Combine(Config.Root,"remote-error.log"),DateTime.Now+" "+e.GetType().Name+" "+remote.Diagnostic);
            Refresh(true);
        }
    }
    bool startingTrial;
    CancellationTokenSource? trialRetry;
    DateTime retryAt;
    async Task BeginTrial(DateTimeOffset? until=null){
        if(startingTrial)return;
        startingTrial=true;
        until??=DateTimeOffset.UtcNow.AddHours(2);
        try{
            for(int attempt=0;!exiting && !service.Paused && DateTimeOffset.UtcNow<until.Value;attempt++){
                try{
                    Refresh();
                    await remote.StartTrial(()=>Refresh(true),until);
                    showingRemote=remote.Available;
                    showingWifi=false;
                    return;
                }catch(Exception e){
                    File.WriteAllText(Path.Combine(Config.Root,"remote-error.log"),DateTime.Now+" "+e.GetType().Name+" "+remote.Diagnostic);
                    if(exiting)return;
                    bool limited=remote.Diagnostic.Contains("429")||remote.Diagnostic.Contains("too many requests",StringComparison.OrdinalIgnoreCase);
                    var delay=TimeSpan.FromMinutes(attempt==0?2:5);
                    if(!limited || attempt>=2 || DateTimeOffset.UtcNow+delay>=until.Value){
                        if(!flags.Contains("--quick") && !limited)MessageBox.Show("临时入口启动失败，请检查 cloudflared 和网络连接。","iDrop");
                        return;
                    }
                    using var retry=trialRetry=new CancellationTokenSource();
                    retryAt=DateTime.Now+delay;
                    Refresh();
                    try{await Task.Delay(delay,retry.Token);}
                    catch(OperationCanceledException){return;}
                    finally{trialRetry=null;}
                }
            }
        }finally{startingTrial=false;if(!exiting)Refresh(true);}
    }
    async Task Listen(){
        restarting=true;
        try{await service.Stop();await service.Start();online=true;}
        catch{online=false;}
        finally{restarting=false;}
        Refresh(true);
    }
    async Task PrepareHotspot(bool manual=false){
        if(exiting || !online || service.Paused || !config.Smart || smart.Busy || service.Current!=null || Config.Testing)return;
        await smart.Ensure(manual);
        if(exiting)return;
        if(service.Current==null && !restarting && !Equals(service.Hotspot,Config.Hotspot()))await Listen();
        else Refresh();
    }
    async void SmartClick(object sender,RoutedEventArgs e){
        if(service.Current!=null || smart.Busy){
            SmartSwitch.IsChecked=config.Smart;
            MessageBox.Show("请在当前操作结束后再切换。","iDrop");return;
        }
        config.Smart=SmartSwitch.IsChecked==true;config.Save();
        showingWifi=false;
        if(config.Smart)await PrepareHotspot(true);
        else await smart.Stop();
        Refresh(true);
    }
    async void ShowWifi(object sender,RoutedEventArgs e){
        if(!showingWifi && !smart.Active)await PrepareHotspot(true);
        showingWifi=!showingWifi && smart.Active;
        Refresh(true);
    }
    void Refresh(bool update=false){
        bool active=smart.Active;
        service.Managed=active;
        if(!active || !config.Smart || service.Paused)showingWifi=false;
        ipItem.Visible=service.HasName && service.Address!=null;
        ipItem.Checked=service.UseIp;
        SmartSwitch.IsEnabled=!smart.Busy;
        hotspotItem.Visible=online&&service.Hotspot!=null&&service.Address!=null;
        hotspotItem.Checked=service.UseHotspot;
        if(!remote.Available)showingRemote=false;
        bool ok=online&&(showingRemote||service.Address!=null||service.Hotspot!=null||Config.Testing)&&!service.Paused;
        remoteItem.Visible=remote.Available;
        remoteItem.Checked=showingRemote;
        remoteItem.Text=showingRemote?"返回局域网配对":"跨网配对";
        stopTrial.Visible=!Config.Testing && remote.Running && (remote.Temporary||!remote.Available);
        stopTrial.Enabled=!startingTrial||trialRetry!=null;
        stopTrial.Text=trialRetry!=null?"取消跨网重试":startingTrial?"正在连接…":remote.Temporary?"关闭临时跨网入口":"临时跨网配对";
        string next=showingWifi?"wifi":PairingLink;
        if(ok&&(update||QR.Source==null||currentQr!=next)){
            string payload=showingWifi?$"WIFI:T:WPA;S:{config.Ssid};P:{config.WifiPassword};;":PairingLink;
            using var data=QRCodeGenerator.GenerateQrCode(payload,QRCodeGenerator.ECCLevel.M);
            using var code=new PngByteQRCode(data);
            QR.Source=ImageOf(code.GetGraphic(6));
            currentQr=next;
        }
        if(!ok)QR.Source=null;
        WifiBtn.Visibility=ok && config.Smart && (active||service.Hotspot==null)?Visibility.Visible:Visibility.Collapsed;
        WifiBtn.Content=showingWifi?"返回配对码":active?"连接高速热点":smart.Busy?"正在准备热点…":"开启高速热点";
        WifiBtn.IsEnabled=!smart.Busy;
        var paired=(DateTime.Now-last).TotalSeconds<60;
        State.Text=!online?"未能启动，正在重试":service.Paused?"已暂停接收":!ok?"等待局域网连接":showingWifi?config.Ssid:showingRemote?(remote.Temporary?"跨网配对 · 临时":"跨网配对"):service.UseHotspot?"热点配对":paired?"手机已配对":"准备接收";
        Light.Fill=new SolidColorBrush(ok?Color.FromRgb(30,174,89):Color.FromRgb(222,144,40));
        tray.Text="iDrop · "+config.DisplayName+" · "+State.Text;
        Hint.Text=!online?"请检查端口 "+Config.Port+" 是否被占用。":!service.Paused&&!ok?"请连接 Wi-Fi 或有线网络。":config.Smart&&!active?smart.Problem:"";
        if(showingRemote && !showingWifi && !service.Paused && remote.Shared)Hint.Text=remote.PairOnline?"":"正在重新连接配对服务…";
        else if(trialRetry!=null)Hint.Text=$"跨网服务限流，{retryAt:HH:mm:ss} 重试。当前为局域网配对码。";
        else if(startingTrial)Hint.Text="正在验证临时跨网入口…";
        else if(remote.Diagnostic!="" && remote.Diagnostic!="ready" && !remote.Temporary)Hint.Text="跨网入口不可用，当前显示局域网配对码";
        Hint.Visibility=Hint.Text.Length>0?Visibility.Visible:Visibility.Collapsed;
        CodeLabel.Visibility=CodeDivider.Visibility=ok&&!showingWifi?Visibility.Visible:Visibility.Collapsed;
        AddressBtn.IsEnabled=ok;
        pauseItem.Text=service.Paused?"恢复接收":"暂停接收";
        PauseBtn.Visibility=service.Paused?Visibility.Visible:Visibility.Collapsed;
        QRBox.Visibility=ok?Visibility.Visible:Visibility.Collapsed;
        Brand.VerticalAlignment=ok?VerticalAlignment.Bottom:VerticalAlignment.Center;
    }
    public void Reveal(){Show();WindowState=WindowState.Normal;Activate();_=PrepareHotspot();}
    async Task Exit(){
        if(service.Current!=null){MessageBox.Show("请先完成或取消当前传输。","iDrop");return;}
        exiting=true;trialRetry?.Cancel();timer.Stop();service.Paused=true;tray.Visible=false;
        while(smart.Busy)await Task.Delay(100);
        await remote.Stop();await smart.Stop();await service.Stop();Application.Current.Shutdown();
    }
    void MoveWindow(object s,MouseButtonEventArgs e){if(e.ChangedButton==MouseButton.Left&&e.LeftButton==MouseButtonState.Pressed)DragMove();}
    void MinMe(object s,RoutedEventArgs e)=>WindowState=WindowState.Minimized;
    void HideMe(object s,RoutedEventArgs e)=>Hide();
    void ShowFolder(object s,RoutedEventArgs e)=>OpenFolder();
    public void OpenFolder(string? target=null,string? folder=null){
        try{var dir=target==null?folder??config.Folder:Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(dir); Process.Start(new ProcessStartInfo("explorer.exe",target==null?"\""+dir+"\"":"/select,\""+target+"\""){UseShellExecute=true});}
        catch{MessageBox.Show("无法打开文件夹，请在设置中更改保存位置。","iDrop");}
    }
    void ToggleSettings(object s,RoutedEventArgs e)=>SetView(Settings.Visibility!=Visibility.Visible);
    void UpdateName(){
        Device.Text=config.DisplayName;
        Device.ToolTip=Device.Text;
        CodeLabel.Text="设备码  "+config.Code;
        DeviceAlias.Text=config.DisplayName;
    }
    void SaveName(){
        var name=DeviceAlias.Text.Trim();
        config.Alias=name==Environment.MachineName?"":name;
        config.Save();
        UpdateName();
    }
    void EditKey(object s,KeyEventArgs e){
        if(e.Key==Key.Enter){e.Handled=true;SetView(false);}
    }
    void SetView(bool on){
        if(!on && Settings.Visibility==Visibility.Visible)SaveName();
        Settings.Visibility=on?Visibility.Visible:Visibility.Collapsed;Home.Visibility=on?Visibility.Collapsed:Visibility.Visible;
        if(!on)Advanced.IsExpanded=false;
        Gear.ToolTip=on?"完成":"设置";
        System.Windows.Automation.AutomationProperties.SetName(Gear,on?"完成":"设置");
        GearIcon.Text=on?"\uE711":"\uE713";
    }
    async void CopyLink(object s,RoutedEventArgs e){
        try{Clipboard.SetText(PairingLink);AddressText.Text="已复制";await Task.Delay(1500);AddressText.Text="复制配对链接";}
        catch{MessageBox.Show("剪贴板正被占用，请稍后再试。");}
    }
    void Pause(object s,RoutedEventArgs e){
        if(service.Current!=null){MessageBox.Show("请先完成或取消当前传输。","iDrop");return;}
        service.Paused=!service.Paused;if(service.Paused)trialRetry?.Cancel();last=default;Refresh(true);
        if(!service.Paused)_=PrepareHotspot();
    }
    void LoginClick(object s,RoutedEventArgs e){try{Config.Startup=StartLogin.IsChecked==true;}catch{StartLogin.IsChecked=Config.Startup;MessageBox.Show("无法修改启动项。");}}
    void ShortcutClick(object s,RoutedEventArgs e){config.Shortcut=Shortcut.IsChecked==true;config.Save();}
    async void Repair(object s,RoutedEventArgs e){
        if(smart.Busy)return;
        if(service.Current!=null){MessageBox.Show("传输期间不能重置配对。");return;}
        if(MessageBox.Show("所有手机需重新扫码，旧快捷指令地址也会失效。","重置配对？",MessageBoxButton.OKCancel,MessageBoxImage.Question)!=MessageBoxResult.OK)return;
        await smart.Stop();
        if(smart.Active)return;
        remote.Reset();config.Reset();remote.StartPairing();showingWifi=false;service.UpdateName();last=default;SetView(false);Refresh(true);
        await PrepareHotspot(true);
    }
    void Choose(object s,RoutedEventArgs e){
        var dlg=new Microsoft.Win32.OpenFolderDialog{Title="选择接收文件夹",InitialDirectory=config.Folder};
        if(dlg.ShowDialog()==true){config.Destination=dlg.FolderName;config.Save();FolderName.Text=config.Folder;}
    }
    void Demo(object s,RoutedEventArgs e){
        if(service.Current!=null)return;
        ShowParcel(new Parcel{Name="IMG_0428.HEIC",Sender="iPhone",Web=true,Size=3201300},true);
    }
    public void ShowParcel(Parcel p,bool demo=false){
        if(banner?.Item==p){banner.Render();return;}
        if(p.Finished)return;
        banner?.Close();
        banner=new Notice(p,demo);
        banner.Closed+=(s,_)=>{if(s==banner)banner=null;};
        banner.Show();banner.Render();
        if(!demo)System.Media.SystemSounds.Asterisk.Play();
#if DEBUG
        if(Config.Testing && p.Multiple && !demo){
            File.AppendAllText(Path.Combine(Config.Root,"batch-log.txt"),p.Files.Length+"\n");
            if(flags.Contains("--snap-batch") && p.Files.Length==100){
                var visible=banner;
                _=Dispatcher.InvokeAsync(async ()=>{
                    await Task.Delay(300);
                    if(visible.IsVisible)Snap(visible,"batch-request");
                    await Task.Delay(310);
                    if(visible.IsVisible)Snap(visible,"batch-progress");
                });
            }
        }
#endif
        if(Config.Testing&&flags.Contains("--auto")&&!demo){
            var b=banner;
            _=Dispatcher.InvokeAsync(async ()=>{await Task.Delay(350);if(b.IsVisible){if(p.Name.StartsWith("reject"))b.Reject(b,new RoutedEventArgs());else b.Approve(b,new RoutedEventArgs());}});
        }
    }
    public static BitmapImage ImageOf(byte[] bytes,int pixels=0){
        using var ms=new MemoryStream(bytes);
        var img=new BitmapImage();img.BeginInit();img.CacheOption=BitmapCacheOption.OnLoad;
        if(pixels>0)img.DecodePixelWidth=pixels;
        img.StreamSource=ms;img.EndInit();img.Freeze();return img;
    }
    static BitmapSource Logo(){
        var v=new DrawingVisual();
        using(var d=v.RenderOpen()){
            var g=new LinearGradientBrush(Color.FromRgb(63,190,255),Color.FromRgb(41,65,225),75);
            g.GradientStops.Add(new GradientStop(Color.FromRgb(0,119,254),.58));
            d.DrawRoundedRectangle(g,null,new Rect(2,2,124,124),31,31);
            foreach(int r in new[]{34,46,58})d.DrawEllipse(null,new Pen(new SolidColorBrush(Color.FromArgb((byte)(196-r*2),221,250,255)),2.4),new Point(64,64),r,r);
            d.DrawGeometry(Brushes.White,null,Geometry.Parse("M 26,63 L 101,28 Q 104,27 103,31 L 77,99 Q 76,102 74,99 L 58,74 87,42 51,69 27,66 Z"));
        }
        var img=new RenderTargetBitmap(128,128,96,96,PixelFormats.Pbgra32);img.Render(v);img.Freeze();return img;
    }
    [DllImport("user32.dll")]static extern bool DestroyIcon(IntPtr i);
    static System.Drawing.Icon TrayIcon(){
        using var ms=new MemoryStream();var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(LogoArt));enc.Save(ms);ms.Position=0;
        using var b=new System.Drawing.Bitmap(ms);var h=b.GetHicon();try{return (System.Drawing.Icon)System.Drawing.Icon.FromHandle(h).Clone();}finally{DestroyIcon(h);}
    }
    static void Snap(Window win,string name){
        win.UpdateLayout();var img=new RenderTargetBitmap((int)win.ActualWidth*2,(int)win.ActualHeight*2,192,192,PixelFormats.Pbgra32);img.Render(win);
        var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(img));using var fs=File.Create(Path.Combine(Config.Root,name+".png"));enc.Save(fs);
    }
    async Task CaptureAll(){
        var icon=new PngBitmapEncoder();icon.Frames.Add(BitmapFrame.Create(LogoArt));
        using(var iconStream=File.Create(Path.Combine(Config.Root,"art.png"))) icon.Save(iconStream);
        await Task.Delay(500);Snap(this,"home");SetView(true);await Task.Delay(170);Snap(this,"settings");SetView(false);
        Demo(this,new RoutedEventArgs());await Task.Delay(380);if(banner!=null)Snap(banner,"incoming");
        banner?.Approve(this,new RoutedEventArgs());await Task.Delay(530);if(banner!=null)Snap(banner,"progress");
        await Task.Delay(1600);if(banner!=null)Snap(banner,"complete");await Exit();
    }
}
public partial class Notice:Window {
    public readonly Parcel Item;
    readonly bool demo;
    bool closed,scheduled;
    public Notice(Parcel p,bool test){
        Item=p;demo=test;
        InitializeComponent();
        Accept.Style=Decline.Style=(Style)MainWindow.Instance.Resources["button"];
        Logo.Source=MainWindow.LogoArt;
        FileIcon.Text=p.Kind=="照片"?"\uEB9F":p.Kind=="视频"?"\uE714":"\uE8A5";
        if(p.Image is {Length:>2} bytes && bytes.Length<60000&&bytes[0]==255 && bytes[1]==216){
            try{Preview.Background=new ImageBrush(MainWindow.ImageOf(bytes,128)){Stretch=Stretch.UniformToFill};}catch{}
        }
        TitleText.Text=test?"iDrop · 预览":p.Sender;
        var area=SystemParameters.WorkArea;
        WindowStartupLocation=WindowStartupLocation.Manual;
        Left=area.Left+(area.Width-Width)/2;
        Top=area.Top+4;
        if(Config.Testing)ContentRendered+=(_,_)=>File.WriteAllText(Path.Combine(Config.Root,"position.json"),
            System.Text.Json.JsonSerializer.Serialize(new{Left,Top,ActualWidth,WorkLeft=area.Left,WorkWidth=area.Width,WorkTop=area.Top}));
        Closed+=(_,_)=>{closed=true;if(!p.Finished&&!p.Decision.Task.IsCompleted)p.Decision.TrySetResult(false);};
        Closing+=(_,e)=>{if(!demo && !p.Finished && p.Decision.Task.IsCompletedSuccessfully && p.Decision.Task.Result){e.Cancel=true;p.Cancel.Cancel();}};
        PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape)Reject(this,new RoutedEventArgs());};
        if(SystemParameters.ClientAreaAnimation){
            Sheet.RenderTransform=new TranslateTransform();
            Loaded+=(_,_)=>{var anim=new DoubleAnimation(-24,0,TimeSpan.FromMilliseconds(285)){EasingFunction=new ExponentialEase{Exponent=5,EasingMode=EasingMode.EaseOut}};
                Sheet.RenderTransform.BeginAnimation(TranslateTransform.YProperty,anim);
                Sheet.BeginAnimation(OpacityProperty,new DoubleAnimation(.35,1,TimeSpan.FromMilliseconds(180)));};
        }
    }
    public void Render(){
        if(closed)return;
        var p=Item;
        var name=p.Caption;
        var ext=Path.GetExtension(name);
        if(!p.Multiple && name.Length>19 && ext.Length<=12)name=name[..Math.Min(12,name.Length-ext.Length)]+"…"+ext;
        FileLabel.Text=name;FileLabel.ToolTip=p.Multiple?string.Join(Environment.NewLine,p.Files.Take(12).Select(f=>f.Name))+
            (p.Files.Length>12?$"\n…共 {p.Files.Length} 个文件":""):p.Name;
        FileSize.Text=p.Size<0&&!p.Finished?"":Config.Size(p.Size<0?p.Done:p.Size);
        Time.Text="";
        if(p.Finished){
            bool ok=p.Error=="";
            Progress.Visibility=Visibility.Collapsed;
            TitleText.Text=demo?"iDrop · 预览":ok?"iDrop · 已接收":"iDrop · 未完成";
            Description.Text=demo?"这是预览，不会保存文件":ok?$"来自 {p.Sender}":p.Multiple&&p.Completed>0?$"已保存 {p.Completed} / {p.Files.Length} 个文件":p.Error;
            Decline.Content="关闭"; Grid.SetColumnSpan(Decline,ok&&!demo?1:3);
            Accept.Content="显示文件";Accept.Visibility=ok&&!demo?Visibility.Visible:Visibility.Collapsed;
            if(!scheduled){scheduled=true;_ = CloseLater();}
        }else if(p.Decision.Task.IsCompleted){
            if(p.Proof!="" && p.Route!="")TitleText.Text="iPhone · "+p.Route;
            Progress.Visibility=Visibility.Visible;
            Progress.IsIndeterminate=p.Size<0;
            Progress.Value=p.Size>0?Math.Clamp(p.Done*100.0/p.Size,0,p.Web?99:100):
                p.Multiple?100.0*p.Completed/p.Files.Length:0;
            Description.Text=p.Multiple?$"正在接收 {Math.Min(p.Completed+1,p.Files.Length)} / {p.Files.Length}  ·  {(int)Progress.Value}%":"正在接收"+p.Kind+"  ·  "+(p.Size<0?Config.Size(p.Done):((int)Progress.Value)+"%");
            Time.Text=p.Done>0?Config.Size((long)(p.Done/Math.Max(.15,p.Watch.Elapsed.TotalSeconds)))+"/s":"";
            Accept.Visibility=Visibility.Collapsed;Grid.SetColumnSpan(Decline,3);Decline.Content="取消传输";
        }else Description.Text=p.Multiple?"接收这些文件？":"接收"+p.Kind+"？";
    }
    async Task CloseLater(){await Task.Delay(8400);if(!closed)Close();}
    public async void Approve(object sender,RoutedEventArgs e){
        if(Item.Finished){if(Item.Saved!="")MainWindow.Instance.OpenFolder(Item.Multiple?null:Item.Saved,Item.Folder);Close();return;}
        if(!Item.Decision.TrySetResult(true))return;
        Render();
        if(demo){
            Item.Watch.Start();
            for(int n=1;n<=32&&!closed;n++){await Task.Delay(45);Item.Done=Item.Size*n/32;Render();}
            Item.Finished=true;Render();
        }
    }
    public void Reject(object s,RoutedEventArgs e){
        if(Item.Finished||demo||Item.Decision.TrySetResult(false)){Close();return;}
        Item.Cancel.Cancel();
    }
}

