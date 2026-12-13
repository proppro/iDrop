using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace Luma;

// A small IPv4 mDNS responder. Answer only A/ANY questions for this device,
// on interfaces already served by iDrop. Never advertise the pairing secret.
internal sealed class LocalName : IDisposable {
    static readonly IPEndPoint Group=new(IPAddress.Parse("224.0.0.251"),5353);
    readonly Socket socket=new(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp);
    readonly Dictionary<int,UnicastIPAddressInformation> links=new();
    readonly byte[] name;
    volatile bool stopped;
    public bool Ready=>!stopped && links.Count!=0;
    public LocalName(string host,params IPAddress?[] addresses){
        name=host.Split('.').SelectMany(label=>new[]{(byte)label.Length}.Concat(Encoding.ASCII.GetBytes(label))).Append((byte)0).ToArray();
        try{
            socket.SetSocketOption(SocketOptionLevel.Socket,SocketOptionName.ReuseAddress,true);
            socket.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.PacketInformation,true);
            socket.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.MulticastTimeToLive,255);
            socket.Ttl=255;
            socket.Bind(new IPEndPoint(IPAddress.Any,5353));
            foreach(var nic in NetworkInterface.GetAllNetworkInterfaces()){
                if(!nic.SupportsMulticast || nic.OperationalStatus!=OperationalStatus.Up)continue;
                var props=nic.GetIPProperties();
                var link=props.UnicastAddresses.FirstOrDefault(a=>addresses.Contains(a.Address));
                if(link==null)continue;
                var idx=props.GetIPv4Properties().Index;
                socket.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.AddMembership,new MulticastOption(Group.Address,idx));
                links[idx]=link;
            }
            if(links.Count>0)_=Listen();else Dispose();
        }catch{Dispose();}
    }
    static int Word(byte[] b,int pos)=>BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(pos));
    // Apple clients can combine A and AAAA questions and compress repeated labels.
    bool Match(byte[] b,int n){
        if(n<12 || Word(b,2)!=0 || Word(b,4)>32)return false;
        int pos=12, matched=-1;
        for(int q=0;q<Word(b,4);q++){
            int start=pos;
            while(pos<n && b[pos] is >0 and <64)pos+=1+b[pos];
            if(pos>=n)return false;
            if(b[pos]==0)pos++;
            else if((b[pos]&192)==192)pos+=2;
            else return false;
            if(pos+4>n)return false;
            bool equal=pos-start==2 && (Word(b,start)&0x3fff)==matched;
            if(pos-start==name.Length){
                equal=true;
                for(int i=0;i<name.Length;i++){
                    int c=b[start+i];
                    if(c is >=65 and <=90)c+=32;
                    if(c!=name[i]){equal=false;break;}
                }
                if(equal)matched=start;
            }
            if(equal && Word(b,pos) is 1 or 255 && (Word(b,pos+2)&32767)==1)return true;
            pos+=4;
        }
        return false;
    }
    byte[] Answer(IPAddress address){
        byte[] header=[0,0,132,0,0,0,0,1,0,0,0,0];
        byte[] record=[0,1,128,1,0,0,0,10,0,4];
        return [..header,..name,..record,..address.GetAddressBytes()];
    }
    static bool SameLink(IPAddress source,UnicastIPAddressInformation link){
        var a=source.GetAddressBytes();var b=link.Address.GetAddressBytes();var m=link.IPv4Mask.GetAddressBytes();
        for(int i=0;i<4;i++)if((a[i]&m[i])!=(b[i]&m[i]))return false;
        return true;
    }
    async Task Listen(){
        var bytes=new byte[9000];
        var recent=new Dictionary<int,long>();
        try{
            while(!stopped){
                var message=await socket.ReceiveMessageFromAsync(bytes.AsMemory(),SocketFlags.None,new IPEndPoint(IPAddress.Any,0));
                var idx=message.PacketInformation.Interface;
                if(!Group.Address.Equals(message.PacketInformation.Address) ||
                    !links.TryGetValue(idx,out var link) || message.RemoteEndPoint is not IPEndPoint source ||
                    !Match(bytes,message.ReceivedBytes) || !SameLink(source.Address,link))continue;
                long now=Environment.TickCount64;
                if(recent.TryGetValue(idx,out long last) && now-last<250)continue;
                recent[idx]=now;
                socket.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.MulticastInterface,link.Address.GetAddressBytes());
                await socket.SendToAsync(Answer(link.Address),SocketFlags.None,Group);
            }
        }catch(SocketException){}catch(ObjectDisposedException){}
        finally{Dispose();}
    }
    public void Dispose(){stopped=true;socket.Dispose();}
}
