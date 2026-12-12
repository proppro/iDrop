using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Net;
using System.Reflection;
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
    const int Block=2*1024*1024;
    WebApplication? server;
    public volatile bool Paused;
    public volatile Parcel? Current;
    public Action? Paired;
    public IPAddress? Address;
    public string Local=>"http://"+(Address??IPAddress.Loopback)+":"+Config.Port;
    public string Link=>Local+"/#"+config.Secret+"&code="+config.Code;
    readonly SemaphoreSlim gate=new(1);
    readonly SemaphoreSlim writing=new(1);
    readonly Queue<string> seen=new();
    readonly Dictionary<string,Queue<DateTime>> requests=new();
    string id="";
    FileStream? file;
    int next;
    string staging="";
    static string Resource(string filename){
        var a=Assembly.GetExecutingAssembly();
        using var sr=new StreamReader(a.GetManifestResourceStream(a.GetManifestResourceNames().First(x=>x.EndsWith("."+filename)))!);
        return sr.ReadToEnd();
    }
    readonly string html=Resource("phone.html").Replace("/*CIPHER*/",Resource("cipher.js")).Replace("/*QR_READER*/",Resource("qr-reader.js"));
    public async Task Start(){
        var builder=WebApplication.CreateSlimBuilder(new WebApplicationOptions{Args=[],ContentRootPath=AppContext.BaseDirectory});
        builder.Logging.ClearProviders();
        Address=Config.Address();
        builder.WebHost.ConfigureKestrel(k=>{
            k.AddServerHeader=false;
            k.Listen(IPAddress.Loopback,Config.Port);
            if(Address!=null)k.Listen(Address,Config.Port);
            k.Limits.MaxRequestBodySize=Limit+1048576;
            k.Limits.MaxConcurrentConnections=18;
            k.Limits.RequestHeadersTimeout=TimeSpan.FromSeconds(10);
            k.Limits.KeepAliveTimeout=TimeSpan.FromSeconds(30);
        });
        server=builder.Build();
        server.Run(Dispatch);
        await server.StartAsync();
    }
    public async Task Stop(){
        var s=server;
        if(s!=null){server=null; using var timeout=new CancellationTokenSource(2500);try{await s.StopAsync(timeout.Token);}catch{}await s.DisposeAsync();}
    }
    static async Task<byte[]> Read(Stream s,int max,CancellationToken ct){
        using var ms=new MemoryStream();
        var buf=new byte[65536];
        int n;
        while((n=await s.ReadAsync(buf,ct))>0){ if(ms.Length+n>max)throw new BadRequest(); ms.Write(buf,0,n); }
        return ms.ToArray();
    }
    byte[] Open(byte[] b,string context){
        if(b.Length<28)throw new BadRequest();
        var data=new byte[b.Length-28];
        using var aes=new AesGcm(config.Key,16);
        aes.Decrypt(b.AsSpan(0,12),b.AsSpan(12,data.Length),b.AsSpan(b.Length-16),data,Encoding.UTF8.GetBytes(context));
        return data;
    }
    byte[] Seal(object json,string context){
        var data=JsonSerializer.SerializeToUtf8Bytes(json);
        var b=new byte[data.Length+28];
        RandomNumberGenerator.Fill(b.AsSpan(0,12));
        using var aes=new AesGcm(config.Key,16);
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
    async Task Dispatch(HttpContext c){
        var r=c.Request; var route=r.Path.Value??"";
        c.Response.Headers.CacheControl="no-store";
        c.Response.Headers["X-Content-Type-Options"]="nosniff";
        c.Response.Headers["Referrer-Policy"]="no-referrer";
        c.Response.Headers["Content-Security-Policy"]="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; img-src blob: data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        try{
            if(r.Host.Value!=$"{c.Connection.LocalIpAddress}:{Config.Port}" || (r.Headers.Origin.Count>0 && r.Headers.Origin!="http://"+r.Host)){
                await Fail(c,403,"请扫描电脑上的二维码"); return;
            }
            if(r.Method=="GET" && route=="/"){c.Response.ContentType="text/html; charset=utf-8"; await c.Response.WriteAsync(html);return;}
            if(r.Method!="POST"){await Fail(c,404,"");return;}
            if(Paused){await Fail(c,423,"电脑已暂停接收");return;}
            if(route!="/chunk"&&!Allowed(c)){await Fail(c,429,"请求太多，请稍后重试");return;}
            if(route.StartsWith("/s/")){
                if(!config.Shortcut || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(route[3..]),Encoding.UTF8.GetBytes(config.Ticket))){
                    await Fail(c,403,"快捷指令未启用，或地址已失效");return;
                }
                await Shortcut(c);return;
            }
            if(route=="/chunk"){await Chunk(c);return;}
            var encrypted=await Read(r.Body,90000,r.HttpContext.RequestAborted);
            var clear=Open(encrypted,route);
            using var json=JsonDocument.Parse(clear);
            var obj=json.RootElement;
            var nonce=Convert.ToHexString(encrypted.AsSpan(0,12));
            lock(seen){if(seen.Contains(nonce))throw new BadRequest();seen.Enqueue(nonce);if(seen.Count>1024)seen.Dequeue();}
            var aad="reply/"+nonce;
            switch(route){
                case "/hello":
                    Paired?.Invoke();
                    await c.Response.Body.WriteAsync(Seal(new{pc=config.DisplayName, code=config.Code, shortcut=config.Shortcut?Local+"/s/"+config.Ticket:""},aad));break;
                case "/offer":
                    var p=new Parcel{Web=true, Sender="iPhone",Name=Config.SafeName(obj.GetProperty("name").GetString()),Size=obj.GetProperty("size").GetInt64()};
                    if(p.Size<0||p.Size>Limit){await Fail(c,413,"每个文件最大 4 GB");return;}
                    if(obj.TryGetProperty("thumb",out var th)&& th.GetString() is string pic && pic.Length is >12 and <74000)p.Image=Convert.FromBase64String(pic);
                    if(!await Begin(c,p))return;
                    try{await c.Response.Body.WriteAsync(Seal(new{session=id},aad));}
                    catch{Finish(p,"连接中断");throw;}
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
            var folder=Directory.CreateDirectory(config.Folder).FullName;
            if(new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace<Math.Max(p.Size,0)+33554432)throw new IOException();
            staging=Path.Combine(folder,".idrop-"+Guid.NewGuid().ToString("N")+".partial");
            file=new FileStream(staging,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous|FileOptions.SequentialScan);
            next=0;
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
        try{file?.Dispose();}catch{}file=null;
        if(staging!=""){try{File.Delete(staging);}catch{}staging="";}
        id=""; Current=null;
        gate.Release();
        if(show)notify(p);
    }
    async Task Write(Parcel p,ReadOnlyMemory<byte> data){
        if(p.Done+data.Length>Limit)throw new BadRequest();
        await file!.WriteAsync(data,p.Cancel.Token);
        p.Done+=data.Length; p.Cancel.CancelAfter(65000);
        if(p.Watch.ElapsedMilliseconds-p.Reported>=90){p.Reported=p.Watch.ElapsedMilliseconds;notify(p);}
    }
    async Task Commit(Parcel p){
        await file!.FlushAsync(p.Cancel.Token);
        file.Dispose();file=null;
        if(OperatingSystem.IsWindows()){
            try{File.WriteAllText(staging+":Zone.Identifier","[ZoneTransfer]\r\nZoneId=3\r\n",Encoding.ASCII);}catch(IOException){}
        }
        var dir=Path.GetDirectoryName(staging)!;
        for(int n=0;n<1000;n++){
            p.Cancel.Token.ThrowIfCancellationRequested();
            var name=n==0?p.Name:$"{Path.GetFileNameWithoutExtension(p.Name)} ({n}){Path.GetExtension(p.Name)}";
            var target=Path.Combine(dir,name);
            try{File.Move(staging,target,false);}
            catch(IOException) when(File.Exists(target)||Directory.Exists(target)){continue;}
            staging="";p.Saved=target;p.Name=name;
            Finish(p);return;
        }
        throw new IOException();
    }
    async Task Chunk(HttpContext c){
        var session=c.Request.Headers["X-Transfer"].ToString();
        if(session=="" || session!=id || !int.TryParse(c.Request.Headers["X-Index"],out int index)){await Fail(c,410,"传输已取消或过期");return;}
        var block=Open(await Read(c.Request.Body,Block+28,c.RequestAborted),"chunk/"+session+"/"+index);
        await writing.WaitAsync();
        try{
            if(Current is not {Web:true} p || session!=id || index!=next){await Fail(c,409,"请重新发送");return;}
            if(block.Length!=Math.Min(Block,p.Size-p.Done)){Finish(p,"长度不匹配");throw new BadRequest();}
            try{
                await Write(p,block);next++;
                if(p.Done==p.Size)await Commit(p);
            }catch{Finish(p,"传输中断，未保存");throw;}
            await c.Response.Body.WriteAsync(Seal(new{done=p.Done},"ok/"+session+"/"+index));
        }finally{writing.Release();}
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
                var buf=new byte[131072];int n;
                while((n=await data.ReadAsync(buf,p.Cancel.Token))>0)await Write(p,buf.AsMemory(0,n));
                if(p.Size>=0 && p.Size!=p.Done)throw new BadRequest();
                await Commit(p);total++;
            }catch{Finish(p,"传输未完成");throw;}
        }while(reader!=null && total<64);
        if(total==0){await Fail(c,400,"请把表单字段类型设为文件");return;}
        c.Response.ContentType="text/plain; charset=utf-8";await c.Response.WriteAsync($"电脑已收到 {total} 个文件");
    }
}

