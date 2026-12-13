using System;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;

namespace Luma;

// Separate from the LAN receiver. A TLS reverse proxy may forward only this
// loopback port, with the original Host header. No public listener or UPnP.
internal sealed class RemoteAccess(Config config, Receiver receiver, MainWindow window) {
    QuickTunnel? tunnel;
    Pairing? pairing;
    public bool Shared=>pairing!=null;
    public bool PairOnline=>pairing?.Online==true;
    public void StartPairing(){
        pairing?.Dispose();
        pairing=null;
        if(origin!=null || Pairing.Endpoint() is not string url)return;
        var host=pairing=new Pairing(config,receiver,url,epoch);
        _=host.Run();
    }
    public string Diagnostic {get;private set;}="";
    bool checking;
    public bool Temporary=>tunnel!=null;
    public async Task StartTrial(Action ended,DateTimeOffset? until=null){
        Diagnostic="launch";
        if(server==null||origin!=null||tunnel!=null||Shared)return;
        var trial=tunnel=new QuickTunnel();
        try{
            var address=await trial.Start(port,()=>window.Dispatcher.BeginInvoke(()=>{
                if(tunnel==trial){EndTrial();ended();}
            }),until);
            if(tunnel!=trial)return;
            checking=true;
            origin=address;
            using var http=new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler{AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(6)};
            for(int i=0;i<6 && tunnel==trial;i++){
                try{
                    using var response=await http.GetAsync(address+"/epoch");
                    if(response.IsSuccessStatusCode && (await response.Content.ReadAsStringAsync())==epoch){
                        checking=false;
                        Diagnostic="ready";
                        return;
                    }
                    Diagnostic="HTTPS "+(int)response.StatusCode;
                }catch(Exception e){Diagnostic="HTTPS "+e.GetType().Name;}
                await Task.Delay(1500);
            }
            throw new IOException();
        }catch{
            if(!checking)Diagnostic=trial.Phase;
            EndTrial();throw;
        }
    }
    public void EndTrial(){
        if(tunnel==null)return;
        checking=false;origin=null;
        var old=tunnel;tunnel=null;old.Dispose();
        Reset();
    }
    readonly int port=Config.Testing?(Config.Peer?49188:49186):49185;
    string Local=>"http://127.0.0.1:"+port;
    volatile string? origin;
    public bool Running=>server!=null;
    public bool Available=>!checking && server!=null && (origin!=null||Shared);
    public string Stun=>origin==null&&(!Shared||Config.Testing)?"":"stun:stun.cloudflare.com:3478";
    byte[] PairKey=>pairing?.Secret??HMACSHA256.HashData(config.RemoteSecret,Encoding.UTF8.GetBytes("iDrop remote v1 "+(origin??Local)));
    public string Link=>(pairing!=null?pairing.Origin+"/pair#":(origin??Local)+"/send#")+Convert.ToHexString(PairKey).ToLowerInvariant()+"&code="+config.Code;
    readonly string epoch=Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    WebApplication? server;
    CoreWebView2Controller? controller;
    readonly SemaphoreSlim negotiate=new(1);
    TaskCompletionSource<string>? pending;
    string sequence="";
    readonly object budget=new();
    int count;
    long start;
    bool Allow(){
        lock(budget){
            long now=Environment.TickCount64;
            if(now-start>=60000){count=0;start=now;}
            return ++count<=120;
        }
    }
    public async Task Start(){
        _=config.RemoteSecret;
        string path=Path.Combine(Config.Root,"remote-origin.txt");
        if(!Config.Testing && File.Exists(path)){
            var input=File.ReadAllText(path).Trim();
            if(Uri.TryCreate(input,UriKind.Absolute,out var url) && url.Scheme=="https" &&
               url.HostNameType==UriHostNameType.Dns && !url.IsLoopback && url.IsDefaultPort &&
               url.GetLeftPart(UriPartial.Authority)==input.TrimEnd('/'))origin="https://"+url.Host;
        }
        var builder=WebApplication.CreateSlimBuilder(new WebApplicationOptions{Args=[],ContentRootPath=AppContext.BaseDirectory});
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>{
            k.AddServerHeader=false;
            k.Listen(IPAddress.Loopback,port);
            k.Limits.MaxRequestBodySize=2097180;
            k.Limits.MaxConcurrentConnections=24;
            k.Limits.RequestHeadersTimeout=TimeSpan.FromSeconds(8);
            k.Limits.KeepAliveTimeout=TimeSpan.FromSeconds(25);
        });
        var app=builder.Build();
        app.UseWebSockets(new WebSocketOptions{KeepAliveInterval=TimeSpan.FromSeconds(25)});
        app.Run(Handle);
        try{await app.StartAsync();server=app;StartPairing();}
        catch{await app.DisposeAsync();throw;}
    }
    async Task Handle(HttpContext c){
        var r=c.Request;
        var res=c.Response;
        string route=r.Path.Value??"";
        string host=r.Host.Value;
        bool loop="http://"+host==Local;
        var source=r.Headers.Origin.ToString();
        res.Headers.CacheControl="no-store";
        res.Headers["Referrer-Policy"]="no-referrer";
        res.Headers["X-Content-Type-Options"]="nosniff";
        res.Headers["Content-Security-Policy"]="default-src 'none'; script-src 'unsafe-inline'; worker-src blob:; style-src 'unsafe-inline'; connect-src 'self' "+(loop?"ws://127.0.0.1:"+port:"wss://"+host)+"; img-src blob: data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        if((!loop && (origin==null || "https://"+host!=origin)) ||
           (source!="" && source!=(loop?Local:origin)) || r.QueryString.HasValue){
            res.StatusCode=403;return;
        }
        if(route=="/stream" && c.WebSockets.IsWebSocketRequest){
            if(source=="" || !Allow() || receiver.Paused || !streams.Wait(0)){res.StatusCode=403;return;}
            try{await StreamChunks(c);}
            catch(Exception ex)when(ex is WebSocketException or OperationCanceledException or IOException){}
            finally{streams.Release();}
            return;
        }
        if(r.Method=="GET"){
            if(route=="/send"){await PhonePage.Send(c);return;}
            if(route=="/epoch"){await res.WriteAsync(epoch);return;}
            if(route=="/status" && loop && !r.Headers.ContainsKey("CF-Connecting-IP")){
                await res.WriteAsync(origin??"local");return;
            }
            if(route=="/host" && loop && !r.Headers.ContainsKey("CF-Connecting-IP")){
                res.ContentType="text/html; charset=utf-8";
                await res.WriteAsync("<!doctype html><meta charset=utf-8><script>"+PhonePage.Resource("rtc-host.js")+"</script>");
                return;
            }
        }
        if(r.Method!="POST" || route is not ("/receipt" or "/signal" or "/hello" or "/probe" or "/offer" or "/chunk" or "/cancel")){
            res.StatusCode=404;return;
        }
        if(route!="/chunk" && !Allow()){res.StatusCode=429;return;}
        if(receiver.Paused){res.StatusCode=423;return;}
        // Each restart invalidates recorded offers, not the saved phone pairing.
        var key=TrafficKey();
        try{await receiver.DispatchRemote(c,key);}
        finally{CryptographicOperations.ZeroMemory(key);}
    }

    volatile RelayCheck? selfTest;
    public async Task CheckRelay(){
        if(!Temporary || !Available || selfTest!=null || origin==null)return;
        var test=selfTest=new RelayCheck();
        try{await test.Run(origin,TrafficKey(),tunnel?.Protocol??"unknown");}
        finally{selfTest=null;}
    }
    readonly SemaphoreSlim streams=new(8);
    byte[] TrafficKey()=>HMACSHA256.HashData(PairKey,Encoding.ASCII.GetBytes(epoch));
    // The first binary message must be an authenticated probe. Remaining
    // messages carry only a session id, block index and AES-GCM ciphertext.
    // Approval, cancellation and file handling share the normal receiver.
    async Task StreamChunks(HttpContext context){
        using var socket=await context.WebSockets.AcceptWebSocketAsync();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        bool ready=false;
        var packet=new byte[20+131072+28];
        var token=deadline.Token;
        while(socket.State==WebSocketState.Open){
            deadline.CancelAfter(ready?120000:8000);
            int n=0,limit=ready?packet.Length:8192;
            while(true){
                if(n>=limit)return;
                var read=await socket.ReceiveAsync(packet.AsMemory(n,limit-n),token);
                if(read.MessageType!=WebSocketMessageType.Binary)return;
                n+=read.Count;
                if(read.EndOfMessage)break;
            }
            int header=ready?20:0;
            if(n<header+28 || receiver.Paused)return;
            var inner=new DefaultHttpContext{RequestAborted=token};
            var request=inner.Request;
            request.Method="POST";
            bool diagnostic=ready && selfTest is {} check &&
                CryptographicOperations.FixedTimeEquals(packet.AsSpan(0,20),check.Marker);
            request.Path=ready && !diagnostic?"/chunk":"/probe";
            request.ContentLength=n-header;
            if(ready){
                request.Headers["X-Transfer"]=Convert.ToHexString(packet,0,16);
                request.Headers["X-Index"]=BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(16,4)).ToString();
            }
            using var body=new MemoryStream(packet,header,n-header,false);
            using var reply=new MemoryStream();
            request.Body=body;
            inner.Response.Body=reply;
            var key=TrafficKey();
            try{await receiver.DispatchRemote(inner,key);}
            finally{CryptographicOperations.ZeroMemory(key);}
            if(inner.Response.StatusCode!=200)return;
            await socket.SendAsync(reply.GetBuffer().AsMemory(0,(int)reply.Length),WebSocketMessageType.Binary,true,token);
            ready=true;
        }
    }
    // Load just the private, local background document, only after a paired
    // phone authenticates. WebView2 supplies the native WebRTC stack.
    async Task<CoreWebView2> Host(){
        if(controller!=null)return controller.CoreWebView2;
        var environment=await CoreWebView2Environment.CreateAsync(null,Path.Combine(Config.Root,"WebRTC"));
        var handle=new WindowInteropHelper(window).EnsureHandle();
        var view=await environment.CreateCoreWebView2ControllerAsync(handle);
        try{
            view.IsVisible=false;
            var web=view.CoreWebView2;
            web.Settings.AreDevToolsEnabled=false;
            web.Settings.AreDefaultContextMenusEnabled=false;
            web.Settings.AreHostObjectsAllowed=false;
            web.PermissionRequested+=(_,e)=>e.State=CoreWebView2PermissionState.Deny;
            web.NewWindowRequested+=(_,e)=>e.Handled=true;
            var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string home=Local+"/host";
            web.NavigationStarting+=(_,e)=>e.Cancel=e.Uri!=home;
            web.WebMessageReceived+=(_,e)=>{
                if(e.Source!=home)return;
                try{
                    using var doc=JsonDocument.Parse(e.WebMessageAsJson);
                    var data=doc.RootElement;
                    if(data.TryGetProperty("ready",out var readyMessage)){ready.TrySetResult();return;}
                    if(data.GetProperty("id").GetString()==sequence)
                        pending?.TrySetResult(data.GetProperty("sdp").GetString()??"");
                }catch{ /* Ignore stale replies. */ }
            };
            web.ProcessFailed+=(_,_)=>{if(controller==view)Reset();};
            web.Navigate(home);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(8));
            controller=view;
            return web;
        }catch{view.Close();throw;}
    }
    public async Task<string> Answer(string sdp,CancellationToken ct){
        if(!await negotiate.WaitAsync(0,ct))return "";
        try{
            return await window.Dispatcher.InvokeAsync(async ()=>{
                try{
                    var web=await Host();
                    ct.ThrowIfCancellationRequested();
                    sequence=Guid.NewGuid().ToString("N");
                    var reply=pending=new(TaskCreationOptions.RunContinuationsAsynchronously);
                    web.PostWebMessageAsJson(JsonSerializer.Serialize(new{id=sequence,sdp,stun=Stun}));
                    return await reply.Task.WaitAsync(TimeSpan.FromSeconds(6),ct);
                }catch{return "";}
                finally{pending=null;}
            }).Task.Unwrap();
        }finally{negotiate.Release();}
    }
    public void Reset(){
        pending?.TrySetCanceled();
        var old=controller;controller=null;
        old?.Close();
    }
    public async Task Stop(){
        pairing?.Dispose();pairing=null;
        EndTrial();Reset();
        if(server!=null){
            using var timeout=new CancellationTokenSource(2500);
            try{await server.StopAsync(timeout.Token);}catch{}
            await server.DisposeAsync();server=null;
        }
    }
}
