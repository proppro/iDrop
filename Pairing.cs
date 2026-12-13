using System;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Luma;

// The outbound socket carries a routing prefix and a single authenticated
// SDP request per guest. It cannot route a POST or any file operations.
internal sealed class Pairing : IDisposable {
    readonly CancellationTokenSource lifetime=new();
    readonly Receiver receiver;
    readonly string epoch;
    readonly Uri address;
    readonly string registration;
    public readonly string Origin;
    public readonly byte[] Secret;
    public volatile bool Online;
    public static string? Endpoint(){
        if(Config.Testing)return Environment.GetCommandLineArgs().Contains("--pair-local")?"http://127.0.0.1:49187":null;
        // Only accept an operator-supplied HTTPS origin shipped with the app.
        var file=Path.Combine(AppContext.BaseDirectory,"pair-origin.txt");
        if(!File.Exists(file))return null;
        var raw=File.ReadAllText(file).Trim().TrimEnd('/');
        if(!Uri.TryCreate(raw,UriKind.Absolute,out var uri)||uri.IsLoopback||
           uri.Scheme!="https"||!uri.IsDefaultPort||uri.HostNameType!=UriHostNameType.Dns||
           uri.GetLeftPart(UriPartial.Authority)!=raw)return null;
        return raw;
    }
    public Pairing(Config config,Receiver receiver,string origin,string epoch){
        this.receiver=receiver;
        this.epoch=epoch;
        Origin=origin;
        Secret=HMACSHA256.HashData(config.RemoteSecret,Encoding.UTF8.GetBytes("iDrop pair v1 "+origin));
        var hostKey=HMACSHA256.HashData(Secret,"register"u8.ToArray());
        registration=Convert.ToHexString(hostKey).ToLowerInvariant();
        CryptographicOperations.ZeroMemory(hostKey);
        string room=Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(registration))).ToLowerInvariant();
        address=new Uri("ws"+origin[4..]+"/host/"+room);
    }
    public byte[] Key()=>HMACSHA256.HashData(Secret,Encoding.ASCII.GetBytes(epoch));
    public async Task Run(){
        var token=lifetime.Token;
        int delay=1;
        while(!token.IsCancellationRequested){
            try{
                using var ws=new ClientWebSocket();
                ws.Options.SetRequestHeader("Authorization","Bearer "+registration);
                ws.Options.SetRequestHeader("X-Epoch",epoch);
                ws.Options.KeepAliveInterval=TimeSpan.FromSeconds(25);
                if(address.IsLoopback)ws.Options.Proxy=null;
                using(var connect=CancellationTokenSource.CreateLinkedTokenSource(token)){
                    connect.CancelAfter(15000);
                    await ws.ConnectAsync(address,connect.Token);
                }
                Online=true;
                delay=1;
                var packet=new byte[49168];
                while(ws.State==WebSocketState.Open){
                    int n=0;
                    while(true){
                        if(n==packet.Length)throw new IOException();
                        var read=ws.ReceiveAsync(packet.AsMemory(n),token).AsTask();
                        ValueWebSocketReceiveResult part;
                        try{part=await read.WaitAsync(TimeSpan.FromSeconds(45),token);}
                        catch(TimeoutException){
                            using var ping=CancellationTokenSource.CreateLinkedTokenSource(token);
                            ping.CancelAfter(15000);
                            await ws.SendAsync("ping"u8.ToArray().AsMemory(),WebSocketMessageType.Text,true,ping.Token);
                            part=await read.WaitAsync(ping.Token);
                        }
                        if(n==0 && part.MessageType==WebSocketMessageType.Text && part.EndOfMessage &&
                           part.Count==4 && packet.AsSpan(0,4).SequenceEqual("pong"u8))break;
                        if(part.MessageType!=WebSocketMessageType.Binary)throw new IOException();
                        n+=part.Count;
                        if(part.EndOfMessage)break;
                    }
                    if(n<44||receiver.Paused)continue;
                    using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);
                    stop.CancelAfter(18000);
                    var c=new DefaultHttpContext{RequestAborted=stop.Token};
                    using var input=new MemoryStream(packet,16,n-16,false);
                    using var output=new MemoryStream();
                    c.Request.Method="POST";
                    c.Request.Path="/signal";
                    c.Request.ContentLength=n-16;
                    c.Request.Body=input;
                    c.Response.Body=output;
                    output.Write(packet,0,16);
                    var key=Key();
                    try{await receiver.DispatchRemote(c,key);}
                    finally{CryptographicOperations.ZeroMemory(key);}
                    if(c.Response.StatusCode!=200||output.Length>49152)continue;
                    await ws.SendAsync(output.GetBuffer().AsMemory(0,(int)output.Length),WebSocketMessageType.Binary,true,stop.Token);
                }
            }catch(Exception ex)when(ex is IOException or WebSocketException or OperationCanceledException or System.Net.Http.HttpRequestException){}
            finally{Online=false;}
            try{await Task.Delay(TimeSpan.FromSeconds(delay)+TimeSpan.FromMilliseconds(Random.Shared.Next(400)),token);}
            catch(OperationCanceledException){return;}
            delay=Math.Min(30,delay*2);
        }
    }
    public void Dispose(){
        lifetime.Cancel();
        CryptographicOperations.ZeroMemory(Secret);
    }
}
