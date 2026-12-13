using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using BadRequest = System.IO.InvalidDataException;

namespace Luma;
public sealed class Receiver(Config config, Action<Parcel> notify) {
    const long Limit=4L*1024*1024*1024;
    const int Overhead=12+16; // AES-GCM nonce and tag
    WebApplication? server;
    public volatile bool Paused;
    public volatile Parcel? Current;
    public Action? Paired;
    public volatile bool Managed;
    public IPAddress? Address;
    public IPAddress? Hotspot;
    public bool UseHotspot,UseIp;
    internal RemoteAccess? Remote;
    static readonly object RemoteKey=new();
    internal Task DispatchRemote(HttpContext c,byte[] key){
        c.Items[RemoteKey]=key;
        return Dispatch(c);
    }
    byte[] Key(HttpContext c)=>c.Items[RemoteKey] as byte[]??config.Key;
    LocalName? resolver;
    public bool HasName=>resolver?.Ready==true;
    string HostName=>config.LocalName+":"+Config.Port;
    string? Endpoint(IPAddress? ip)=>ip==null?null:ip+":"+Config.Port;
    string? Lan=>Endpoint(Config.Testing?IPAddress.Loopback:Address);
    string? Direct=>Endpoint(Hotspot);
    string? LastLan;
    public void UpdateName(){
        resolver?.Dispose();
        if(!Config.Testing)resolver=new LocalName(config.LocalName,Address,Hotspot);
        var routes=new[]{Lan,Direct,HasName?HostName:null,Config.Testing?null:"192.168.137.1:49182"};
        allowedConnections=string.Join(" ",routes.Where(x=>x!=null).Distinct().Select(x=>"http://"+x));
    }
    public string Local=>"http://"+((UseHotspot?Hotspot:null)??Address??IPAddress.Loopback)+":"+Config.Port;
    public string Link=>(HasName&&!UseIp&&!UseHotspot?"http://"+HostName:Local)+"/#"+config.Secret+"&code="+config.Code;
    readonly SemaphoreSlim gate=new(1);
    readonly SemaphoreSlim writing=new(1);
    // Independent reads can overlap. Only the next authenticated block can
    // write, advance the approved manifest or publish a completed file.
    sealed class Slot {
        public bool Busy;
        public TaskCompletionSource? Waiting;
        public byte[] Encrypted=[], Plain=[];
        public void Reserve(int size){
            if(Encrypted.Length>=size+Overhead+1)return;
            size=(int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(size,4096));
            Encrypted=new byte[size+Overhead+1];
            Plain=new byte[size];
        }
    }
    sealed class Upload(Slot[] slots) {
        public readonly Slot[] Slots=slots;
        public int Next;
        public long Offset;
    }
    // Per-offer proof travels only inside encrypted messages. Keep no names,
    // paths, file data or pairing keys in the short-lived receipt history.
    sealed record Receipt(string Proof,int Next,long Done,int Completed,bool Saved,long At);
    readonly Queue<Receipt> recent=new();
    void Record(Parcel p,int next){
        if(p.Proof=="")return;
        var entry=new Receipt(p.Proof,next,p.Done,p.Completed,true,Environment.TickCount64);
        lock(recent){
            while(recent.Count>=32)recent.Dequeue();
            recent.Enqueue(entry);
        }
    }
    async Task<Receipt?> Lookup(string proof,CancellationToken token){
        if(proof.Length!=64)return null;
        await writing.WaitAsync(token);
        try{
            if(Current is {Web:true} p && p.Proof==proof && upload!=null)
                return new(proof,upload.Next,p.Done,p.Completed,false,Environment.TickCount64);
            lock(recent){
                while(recent.Count>0 && Environment.TickCount64-recent.Peek().At>600000)recent.Dequeue();
                return recent.FirstOrDefault(x=>x.Proof==proof);
            }
        }finally{writing.Release();}
    }
    Upload? upload;
    WeakReference<Slot[]>? previous;
    Upload NewUpload(int window){
        // A cancelled network read can outlive its session. Never lend out
        // either buffer until both handlers have finished wiping plaintext.
        if(previous!=null && previous.TryGetTarget(out var slots) &&
            slots.Length==window && slots.All(x=>!Volatile.Read(ref x.Busy) && x.Waiting==null))
            return new Upload(slots);
        var fresh=new Upload(Enumerable.Range(0,window).Select(_=>new Slot()).ToArray());
        previous=new WeakReference<Slot[]>(fresh.Slots);
        return fresh;
    }
    string allowedConnections="";
    readonly Queue<string> seen=new();
    readonly Dictionary<string,Queue<DateTime>> requests=new();
    volatile string id="";
    IncomingFile? file;

    public async Task Start(){
        var builder=WebApplication.CreateSlimBuilder(new WebApplicationOptions{Args=[],ContentRootPath=AppContext.BaseDirectory});
        builder.Logging.ClearProviders();
        var oldLan=Lan;
        Address=Config.Address();
        if(oldLan!=null && oldLan!=Lan)LastLan=oldLan;
        Hotspot=Config.Hotspot();
        UseHotspot=Hotspot!=null&&(UseHotspot||Address==null);
        builder.WebHost.ConfigureKestrel(k=>{
            k.AddServerHeader=false;
            k.Listen(IPAddress.Loopback,Config.Port);
            if(Address!=null)k.Listen(Address,Config.Port);
            if(Hotspot!=null&&!Hotspot.Equals(Address))k.Listen(Hotspot,Config.Port);
            k.Limits.MaxRequestBodySize=Limit+1048576;
            k.Limits.MaxConcurrentConnections=18;
            k.Limits.RequestHeadersTimeout=TimeSpan.FromSeconds(10);
            k.Limits.KeepAliveTimeout=TimeSpan.FromSeconds(30);
        });
        server=builder.Build();
        server.Run(Dispatch);
        await server.StartAsync();
        UpdateName();
    }
    public async Task Stop(){
        resolver?.Dispose();resolver=null;
        var s=server;
        if(s!=null){server=null; using var timeout=new CancellationTokenSource(2500);try{await s.StopAsync(timeout.Token);}catch{}await s.DisposeAsync();}
    }
    // Keep one extra byte for detecting oversized bodies without Content-Length.
    static async ValueTask<int> ReadBounded(HttpRequest r,Memory<byte> destination,CancellationToken ct){
        int max=destination.Length-1;
        if(r.ContentLength is long length){
            if(length<0 || length>max)throw new BadRequest();
            await r.Body.ReadExactlyAsync(destination[..(int)length],ct);
            return (int)length;
        }
        int used=0;
        while(used<=max){
            int n=await r.Body.ReadAsync(destination[used..],ct);
            if(n==0)return used;
            used+=n;
        }
        throw new BadRequest();
    }
    static void Open(byte[] key,ReadOnlySpan<byte> b,Span<byte> data,string context){
        if(b.Length!=data.Length+Overhead)throw new BadRequest();
        using var aes=new AesGcm(key,16);
        aes.Decrypt(b[..12],b[12..^16],b[^16..],data,Encoding.UTF8.GetBytes(context));
    }
    async ValueTask<(byte[] Clear,string Nonce)> ReadMessage(HttpRequest r,string route){
        int limit=route switch{"/offer"=>1024*1024,"/probe"=>192*1024,_=>90000};
        if(r.ContentLength>limit)throw new BadRequest();
        int capacity=(int)(r.ContentLength??limit)+1;
        var body=ArrayPool<byte>.Shared.Rent(capacity);
        try{
            int n=await ReadBounded(r,body.AsMemory(0,capacity),r.HttpContext.RequestAborted);
            if(n<Overhead)throw new BadRequest();
            var clear=new byte[n-Overhead];
            Open(Key(r.HttpContext),body.AsSpan(0,n),clear,route);
            return (clear,Convert.ToHexString(body.AsSpan(0,12)));
        }finally{ArrayPool<byte>.Shared.Return(body);}
    }
    static byte[] Seal(byte[] key,object json,string context){
        var data=JsonSerializer.SerializeToUtf8Bytes(json);
        var b=new byte[data.Length+Overhead];
        RandomNumberGenerator.Fill(b.AsSpan(0,12));
        using var aes=new AesGcm(key,16);
        aes.Encrypt(b.AsSpan(0,12),data,b.AsSpan(12,data.Length),b.AsSpan(b.Length-16),Encoding.UTF8.GetBytes(context));
        return b;
    }
    static async Task Fail(HttpContext c,int code,string msg){
        if(c.Response.HasStarted)return;
        c.Response.StatusCode=code;
        c.Response.ContentType="text/plain; charset=utf-8";
        try{await c.Response.WriteAsync(msg);}catch{}
    }
    bool Allowed(HttpContext c){
        var ip=c.Connection.RemoteIpAddress!.ToString();
        lock(requests){
            if(!requests.TryGetValue(ip,out var q))requests[ip]=q=new();
            var now=DateTime.UtcNow;
            while(q.Count>0 && (now-q.Peek()).TotalSeconds>60)q.Dequeue();
            if(q.Count>=40)return false;
            q.Enqueue(now);return true;
        }
    }
    // Only permit encrypted operations across the receiver's own interfaces.
    // The optional Shortcut URL is never made available to cross-origin calls.
    bool ValidateOrigin(HttpContext c,string route){
        var r=c.Request;
        string host=r.Host.Value;
        if(host!=Endpoint(c.Connection.LocalIpAddress) && !(HasName && host==HostName))return false;
        var origin=r.Headers.Origin.ToString();
        if(origin=="" || origin=="http://"+host)return true;
        if(route is not ("/hello" or "/offer" or "/probe" or "/chunk" or "/cancel"))return false;
        if(!origin.StartsWith("http://",StringComparison.Ordinal))return false;
        var source=origin[7..];
        if(source.Length==0 || (source!=HostName && source!=Lan && source!=Direct && source!=LastLan &&
            !(source=="192.168.137.1:49182" && !Config.Testing)))return false;
        c.Response.Headers.AccessControlAllowOrigin=origin;
        c.Response.Headers.Vary="Origin";
        return true;
    }
    async Task Dispatch(HttpContext c){
        var r=c.Request; var route=r.Path.Value??"";
        c.Response.Headers.CacheControl="no-store";
        c.Response.Headers["X-Content-Type-Options"]="nosniff";
        c.Response.Headers["Referrer-Policy"]="no-referrer";
        if(route=="/")
            c.Response.Headers["Content-Security-Policy"]=$"default-src 'none'; script-src 'unsafe-inline'; worker-src blob:; style-src 'unsafe-inline'; connect-src 'self' {allowedConnections}; img-src blob: data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        try{
            bool remote=c.Items.ContainsKey(RemoteKey);
            if(!remote && (!ValidateOrigin(c,route)||route=="/signal")){
                await Fail(c,403,"请扫描电脑上的二维码");return;
            }
            if(r.Method=="OPTIONS" && route is "/chunk" or "/offer" or "/hello" or "/cancel" or "/probe"){
                c.Response.Headers.AccessControlAllowMethods="POST";
                c.Response.Headers.AccessControlAllowHeaders="X-Transfer, X-Index, Content-Type";
                c.Response.Headers.AccessControlMaxAge="300";
                c.Response.StatusCode=204;return;
            }
            if(r.Method=="GET" && route=="/"){await PhonePage.Send(c);return;}
            if(r.Method!="POST"){await Fail(c,404,"");return;}
            if(Paused){await Fail(c,423,"电脑已暂停接收");return;}
            if(!remote && route!="/chunk"&&!Allowed(c)){await Fail(c,429,"请求太多，请稍后重试");return;}
            if(route.StartsWith("/s/")){
                if(!config.Shortcut || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(route[3..]),Encoding.UTF8.GetBytes(config.Ticket))){
                    await Fail(c,403,"快捷指令未启用，或地址已失效");return;
                }
                await Shortcut(c);return;
            }
            if(route=="/chunk"){await Chunk(c);return;}
            var (clear,nonce)=await ReadMessage(r,route);
            using var json=JsonDocument.Parse(clear);
            var obj=json.RootElement;
            lock(seen){if(seen.Contains(nonce))throw new BadRequest();seen.Enqueue(nonce);if(seen.Count>1024)seen.Dequeue();}
            var aad="reply/"+nonce;
            switch(route){
                case "/receipt" when remote:
                    var status=await Lookup(obj.GetProperty("proof").GetString()??"",c.RequestAborted);
                    if(status==null){await Fail(c,410,"接收已结束或确认已过期");return;}
                    await c.Response.Body.WriteAsync(Seal(Key(c),new{next=status.Next,done=status.Done,
                        completed=status.Completed,saved=status.Saved},aad));
                    break;
                case "/signal":
                    var sdp=obj.GetProperty("sdp").GetString();
                    if(sdp==null || sdp.Length>32768 || !sdp.StartsWith("v=0") || !sdp.Contains("m=application ") ||
                       sdp.Contains("m=audio ") || sdp.Contains("m=video "))throw new BadRequest();
                    var answer=await Remote!.Answer(sdp,c.RequestAborted);
                    await c.Response.Body.WriteAsync(Seal(Key(c),new{code=config.Code,sdp=answer},aad));break;
                case "/hello":
                    if(remote){
                        await c.Response.Body.WriteAsync(Seal(Key(c),new{pc=config.DisplayName,code=config.Code,
                            shortcut="",stun=Remote!.Stun},aad));break;
                    }
                    if(!obj.TryGetProperty("quiet",out _))Paired?.Invoke();
                    bool sameOrigin=r.Headers.Origin.Count==0 || r.Headers.Origin=="http://"+r.Host.Value;
                    await c.Response.Body.WriteAsync(Seal(Key(c),new{
                        pc=config.DisplayName,code=config.Code,
                        shortcut=config.Shortcut&&sameOrigin?"http://"+r.Host.Value+"/s/"+config.Ticket:"",
                        lan=Lan,direct=Direct,here=Endpoint(c.Connection.LocalIpAddress),
                        smart=config.Smart,ssid=Managed?config.Ssid:null,stable=HasName?HostName:null
                    },aad));break;
                case "/probe":
                    await c.Response.Body.WriteAsync(Seal(Key(c),new{code=config.Code,bytes=clear.Length},aad));break;
                case "/offer":
                    var modern=obj.TryGetProperty("files",out var list);
                    if(modern && (list.ValueKind!=JsonValueKind.Array || list.GetArrayLength() is <1 or >1000)){
                        await Fail(c,413,"每批请选择 1 至 1000 个文件");return;
                    }
                    static Parcel.Entry ParseFile(JsonElement item)=>
                        new(Config.SafeName(item.GetProperty("name").GetString()),item.GetProperty("size").GetInt64());
                    Parcel.Entry[] files=modern?list.EnumerateArray().Select(ParseFile).ToArray():[ParseFile(obj)];
                    if(files.Any(f=>f.Size<0||f.Size>Limit)){await Fail(c,413,"每个文件最大 4 GB");return;}
                    var p=new Parcel{Web=true,Sender=remote?"iPhone · 跨网":"iPhone",Name=files[0].Name,Size=files.Sum(f=>f.Size),
                        Files=files,Summary=Parcel.Describe(files),Window=modern?2:1};
                    // Versioned opt-in keeps LAN, old pages and legacy clients unchanged.
                    if(remote && modern && obj.TryGetProperty("stream",out var mode)){
                        // Older paired pages also understand the smaller 64 KiB ticket.
                        if(mode.GetString()=="direct" && r.Host.Host=="127.0.0.1"){p.BlockSize=65536;p.Window=8;}
                        else if(mode.GetString()=="parallel"){p.BlockSize=65536;p.Window=32;}
                        else if(mode.GetString()=="fast"){p.BlockSize=65536;p.Window=8;}
                        else if(mode.GetString()=="http"){p.BlockSize=131072;p.Window=4;}
                    }
                    if(remote && modern && obj.TryGetProperty("recover",out var canRecover) && canRecover.ValueKind==JsonValueKind.True)
                        p.Proof=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                    if(obj.TryGetProperty("thumb",out var th)&& th.GetString() is string pic && pic.Length is >12 and <74000)p.Image=Convert.FromBase64String(pic);
                    if(!await Begin(c,p))return;
                    try{
                        object ticket=p.Proof==""?new{session=id,block=p.BlockSize,window=p.Window}:
                            new{session=id,block=p.BlockSize,window=p.Window,proof=p.Proof};
                        await c.Response.Body.WriteAsync(Seal(Key(c),ticket,aad));
                    }
                    catch{p.Cancel.Cancel();throw;}
                    break;
                case "/cancel":
                    if(Current is {Web:true} current && id!="" && obj.GetProperty("session").GetString()==id)current.Cancel.Cancel();
                    await c.Response.WriteAsync("OK");break;
                default: await Fail(c,404,""); break;
            }
        }catch(CryptographicException){await Fail(c,403,"配对已失效，请重新扫码");}
        catch(OperationCanceledException){await Fail(c,408,"传输已取消");}
        catch(IOException){await Fail(c,400,"传输中断，请检查文件和网络");}
        catch(Exception){await Fail(c,400,"请求无效，请重新选择文件");}
    }
    async Task<bool> Begin(HttpContext c,Parcel p){
        if(!gate.Wait(0)){await Fail(c,409,"电脑正在接收其他文件，请稍后再试");return false;}
        Current=p;
        try{
            p.Cancel.CancelAfter(TimeSpan.FromSeconds(60));
            using var stop=c.RequestAborted.Register(()=>p.Cancel.Cancel());
            notify(p);
            var ok=await p.Decision.Task.WaitAsync(p.Cancel.Token);
            if(!ok){Finish(p,"已拒绝",false);await Fail(c,409,"电脑已拒绝");return false;}
            p.Cancel.Token.ThrowIfCancellationRequested();
            p.Folder=config.Folder;
            file=new IncomingFile(p.Folder,p.Size);
            if(p.Web)upload=NewUpload(p.Window);
            id=Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            p.Watch.Start();
            p.Cancel.CancelAfter(65000);
            if(p.Web)p.Cancel.Token.Register(()=>_ = Abandon(p));
            notify(p);
            return true;
        }catch(OperationCanceledException){Finish(p,"请求已取消或超时");await Fail(c,408,"请求已取消或超时");}
        catch(Exception){Finish(p,"无法保存，请检查目录和剩余空间");await Fail(c,507,"电脑无法保存文件");}
        return false;
    }
    async Task Abandon(Parcel p){
        await writing.WaitAsync();
        try{if(Current==p)Finish(p,"传输已取消或超时");}finally{writing.Release();}
    }
    void Finish(Parcel p,string error="",bool show=true){
        if(Current!=p || p.Finished)return;
        p.Finished=true; p.Error=error;
        p.Cancel.CancelAfter(Timeout.Infinite);
        p.Watch.Stop();
        file?.Dispose();file=null;
        if(upload!=null)foreach(var slot in upload.Slots)slot.Waiting?.TrySetCanceled();
        upload=null;
        id=""; Current=null;
        gate.Release();
        if(show)notify(p);
    }
    async Task Write(Parcel p,ReadOnlyMemory<byte> data){
        if(!p.Web && p.Done+data.Length>Limit)throw new BadRequest();
        await file!.WriteAsync(data,p.Cancel.Token);
        p.Done+=data.Length; p.Cancel.CancelAfter(65000);
        if(!p.Web)Report(p);
    }
    void Report(Parcel p){
        if(p.Watch.ElapsedMilliseconds-p.Reported>=90){p.Reported=p.Watch.ElapsedMilliseconds;notify(p);}
    }
    async Task Commit(Parcel p){
        p.Saved=await file!.Commit(p.Name,p.Cancel.Token);
        p.Name=Path.GetFileName(p.Saved);
        Finish(p);
    }
    async Task SaveBlock(Parcel p,Upload state,ReadOnlyMemory<byte> bytes){
        var entry=p.Files[p.Completed];
        if(bytes.Length!=Math.Min(p.BlockSize,entry.Size-state.Offset))throw new BadRequest();
        await Write(p,bytes);
        state.Offset+=bytes.Length;
        if(state.Offset==entry.Size){
            p.Saved=await file!.Commit(entry.Name,p.Cancel.Token);
            p.Completed++;
            state.Offset=0;
            if(p.Completed==p.Files.Length){
                p.Name=Path.GetFileName(p.Saved);
                Record(p,state.Next+1);
                Finish(p);
                return;
            }
            file.Dispose();
            file=new IncomingFile(p.Folder,p.Files[p.Completed].Size);
        }
        Report(p);
        state.Next++;
        var next=state.Slots[state.Next%state.Slots.Length];
        next.Waiting?.TrySetResult();
        next.Waiting=null;
    }
    async Task Chunk(HttpContext c){
        var session=c.Request.Headers["X-Transfer"].ToString();
        if(session=="" || session!=id || !int.TryParse(c.Request.Headers["X-Index"],out int index)){
            await Fail(c,410,"传输已取消或过期");return;
        }
        Parcel p;
        Upload state;
        Slot slot;
        Task turn;
        await writing.WaitAsync(c.RequestAborted);
        try{
            if(Current is not {Web:true} active || upload==null || session!=id ||
                (active.Proof!="" && !c.Items.ContainsKey(RemoteKey)) ||
                index<upload.Next || index>=upload.Next+active.Window || Volatile.Read(ref upload.Slots[index%active.Window].Busy)){
                await Fail(c,409,"请重新发送");return;
            }
            p=active;
            state=upload;
            slot=state.Slots[index%active.Window];
            Volatile.Write(ref slot.Busy,true);
            turn=index==state.Next?Task.CompletedTask:
                (slot.Waiting??=new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }finally{writing.Release();}
        long done;
        int completed;
        try{
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted,p.Cancel.Token);
            long length=c.Request.ContentLength??(p.BlockSize+Overhead);
            if(length>p.BlockSize+Overhead || length<Overhead)throw new BadRequest();
            slot.Reserve((int)length-Overhead);
            int n=await ReadBounded(c.Request,slot.Encrypted.AsMemory(0,(int)length+1),stop.Token);
            if(n<Overhead)throw new BadRequest();
            int size=n-Overhead;
            Open(Key(c),slot.Encrypted.AsSpan(0,n),slot.Plain.AsSpan(0,size),"chunk/"+session+"/"+index);
            try{
                await turn.WaitAsync(stop.Token);
                await writing.WaitAsync(stop.Token);
                try{
                    if(Current!=p || state.Next!=index)throw new OperationCanceledException();
                    if(p.Proof!="")p.Route=c.Request.Host.Host=="127.0.0.1"?"直连":"中转";
                    try{await SaveBlock(p,state,slot.Plain.AsMemory(0,size));}
                    catch{Finish(p,"传输中断");throw;}
                    done=p.Done;
                    completed=p.Completed;
                }finally{writing.Release();}
            }finally{CryptographicOperations.ZeroMemory(slot.Plain.AsSpan(0,size));}
        }finally{Volatile.Write(ref slot.Busy,false);}
        await c.Response.Body.WriteAsync(Seal(Key(c),new{done,completed},"ok/"+session+"/"+index));
    }
    async Task Shortcut(HttpContext c){
        var r=c.Request;
        if(!MediaTypeHeaderValue.TryParse(r.ContentType,out var mt)){await Fail(c,400,"请选择文件");return;}
        var boundary=HeaderUtilities.RemoveQuotes(mt.Boundary).Value;
        MultipartReader? reader=null;
        if(mt.MediaType=="multipart/form-data" && boundary is { Length: >0 and <=128 })reader=new MultipartReader(boundary,r.Body){BodyLengthLimit=Limit};
        int total=0;
        do{
            Stream data; string? name;long len;
            if(reader!=null){
                var part=await reader.ReadNextSectionAsync(c.RequestAborted);
                if(part==null)break;
                var cd=part.GetContentDispositionHeader();
                if(cd==null || !cd.IsFileDisposition())continue;
                name=HeaderUtilities.RemoveQuotes(cd.FileNameStar.HasValue?cd.FileNameStar:cd.FileName).Value;
                data=part.Body;len=-1;
            }else{
                data=r.Body;len=r.ContentLength??-1;
                name=Uri.UnescapeDataString(r.Headers["X-Filename"].ToString());
                if(name=="")name="iPhone-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+(mt.MediaType.Value switch{"image/jpeg"=>".jpg","image/png"=>".png","video/quicktime"=>".mov","image/heic"=>".heic","application/pdf"=>".pdf",_=>".bin"});
            }
            var p=new Parcel{Sender="iPhone 快捷指令",Name=Config.SafeName(name),Size=len};
            if(!await Begin(c,p))return;
            try{
                var buf=ArrayPool<byte>.Shared.Rent(131072);
                try{
                    int n;
                    while((n=await data.ReadAsync(buf,p.Cancel.Token))>0)await Write(p,buf.AsMemory(0,n));
                }finally{ArrayPool<byte>.Shared.Return(buf,clearArray:true);}
                if(p.Size>=0 && p.Size!=p.Done)throw new BadRequest();
                await Commit(p);total++;
            }catch{Finish(p,"传输未完成");throw;}
        }while(reader!=null && total<64);
        if(total==0){await Fail(c,400,"请把表单字段类型设为文件");return;}
        c.Response.ContentType="text/plain; charset=utf-8";await c.Response.WriteAsync($"电脑已收到 {total} 个文件");
    }
}

