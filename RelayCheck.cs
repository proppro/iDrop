using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Luma;

// Optional, one-shot test across the actual HTTPS tunnel. Sends synthetic
// authenticated probes only, never an offer, user data, or a pairing fragment.
internal sealed class RelayCheck {
    internal readonly byte[] Marker=RandomNumberGenerator.GetBytes(20);
    static readonly byte[] Probe=Encoding.ASCII.GetBytes("/probe");
    static byte[] Packet(byte[] key,byte[] marker,int size){
        var packet=new byte[marker.Length+size+28];
        marker.CopyTo(packet,0);
        var iv=packet.AsSpan(marker.Length,12);
        RandomNumberGenerator.Fill(iv);
        var plain=Encoding.UTF8.GetBytes("{\"pad\":\""+new string('x',size-10)+"\"}");
        using var aes=new AesGcm(key,16);
        aes.Encrypt(iv,plain,packet.AsSpan(marker.Length+12,size),packet.AsSpan(packet.Length-16),Probe);
        return packet;
    }
    static async Task Read(ClientWebSocket ws,byte[] packet,int header,byte[] key,CancellationToken token){
        var reply=new byte[1024];
        int n=0;
        while(true){
            var read=await ws.ReceiveAsync(reply.AsMemory(n),token);
            if(read.MessageType!=WebSocketMessageType.Binary)throw new IOException();
            n+=read.Count;
            if(n>=reply.Length)throw new IOException();
            if(read.EndOfMessage)break;
        }
        Verify(reply,n,packet,header,key);
    }
    static void Verify(byte[] reply,int n,byte[] packet,int header,byte[] key){
        if(n<28)throw new IOException();
        var data=new byte[n-28];
        using var aes=new AesGcm(key,16);
        aes.Decrypt(reply.AsSpan(0,12),reply.AsSpan(12,n-28),reply.AsSpan(n-16,16),data,
            Encoding.ASCII.GetBytes("reply/"+Convert.ToHexString(packet,header,12)));
        using var doc=JsonDocument.Parse(data);
        if(doc.RootElement.GetProperty("bytes").GetInt32()!=packet.Length-header-28)throw new IOException();
    }
    public async Task Run(string origin,byte[] key,string protocol){
        string log=Path.Combine(Config.Root,"relay-check.log");
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(105));
        var token=deadline.Token;
        try{
            await File.WriteAllTextAsync(log,$"protocol={protocol}\n");
            var address=new Uri("wss"+origin[5..]+"/stream");
            var sockets=Enumerable.Range(0,3).Select(_=>new ClientWebSocket()).ToArray();
            try{
                await Task.WhenAll(sockets.Select(async ws=>{
                    ws.Options.SetRequestHeader("Origin",origin);
                    await ws.ConnectAsync(address,token);
                    var p=Packet(key,Array.Empty<byte>(),512);
                    await ws.SendAsync(p.AsMemory(),WebSocketMessageType.Binary,true,token);
                    await Read(ws,p,0,key,token);
                }));
                foreach(int count in new[]{1,3}){
                    var packets=Enumerable.Range(0,36).Select(_=>Packet(key,Marker,65536)).ToArray();
                    var watch=Stopwatch.StartNew();
                    await Task.WhenAll(sockets.Take(count).Select(async (ws,lane)=>{
                        int sent=lane;
                        for(int i=lane;i<packets.Length;i+=count){
                            while(sent<packets.Length && sent<i+(count==1?8:30)){
                                await ws.SendAsync(packets[sent].AsMemory(),WebSocketMessageType.Binary,true,token);
                                sent+=count;
                            }
                            await Read(ws,packets[i],Marker.Length,key,token);
                        }
                    }));
                    await File.AppendAllTextAsync(log,$"streams={count} payload=2359296 ms={watch.ElapsedMilliseconds}\n");
                }
            }finally{foreach(var ws in sockets)ws.Dispose();}
            using var http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false});
            http.DefaultRequestHeaders.Add("Origin",origin);
            async Task ProbeHttp(int size){
                var p=Packet(key,Array.Empty<byte>(),size);
                using var content=new ByteArrayContent(p);
                using var response=await http.PostAsync(origin+"/probe",content,token);
                response.EnsureSuccessStatusCode();
                var data=await response.Content.ReadAsByteArrayAsync(token);
                Verify(data,data.Length,p,0,key);
            }
            await ProbeHttp(512);
            var elapsed=Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0,4).Select(async lane=>{
                for(int i=lane;i<18;i+=4)await ProbeHttp(131072);
            }));
            await File.AppendAllTextAsync(log,$"http=4 payload=2359296 ms={elapsed.ElapsedMilliseconds}\n");
        }catch(Exception ex){
            try{await File.AppendAllTextAsync(log,ex.GetType().Name);}catch{}
        }finally{CryptographicOperations.ZeroMemory(key);}
    }
}
