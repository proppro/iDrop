// A stable origin can remember several computers. Only a non-secret
// selector remains in the address bar after the initial QR scan.
function savedComputers(){
  try{
    const list=JSON.parse(localStorage.getItem('idrop.paired')||'[]')
    return list.filter(p=>/^[0-9a-f]{32}$/.test(p.id)&&/^[A-F0-9]{6}$/.test(p.code)&&
      typeof p.name==='string'&&/^[0-9a-f]{64}$/i.test(p.secret)).slice(0,24)
  }catch{return []}
}
function storeComputers(list){
  try{localStorage.setItem('idrop.paired',JSON.stringify(list));return true}
  catch{return false}
}
async function pairDirect(raw,expected,disconnected){
  if(!crypto.subtle||!window.RTCPeerConnection)throw Error('请使用支持直连的 Safari 打开配对页')
  const hmac=await crypto.subtle.importKey('raw',raw,{name:'HMAC',hash:'SHA-256'},false,['sign'])
  const encode=s=>new TextEncoder().encode(s)
  const sign=s=>crypto.subtle.sign('HMAC',hmac,encode(s))
  const hex=b=>Array.from(new Uint8Array(b),v=>v.toString(16).padStart(2,'0')).join('')
  const room=hex(await crypto.subtle.digest('SHA-256',encode(hex(await sign('register')))))
  const local=location.hostname==='127.0.0.1'
  const pc=new RTCPeerConnection({iceServers:local?[]:[{urls:'stun:stun.cloudflare.com:3478'}]})
  const dc=pc.createDataChannel('idrop-v1',{ordered:true})
  let socket,transfer,finished=false,alarm
  const failed=()=>Error('直连未建立，请确认电脑在线或使用局域网配对')
  function dispose(){
    finished=true
    socket?.close()
    pc.close()
    transfer?.dispose()
  }
  async function negotiate(){
    const session=new Promise((resolve,reject)=>{
      socket=new WebSocket((local?'ws://':'wss://')+location.host+'/join/'+room)
      socket.binaryType='arraybuffer'
      socket.onmessage=e=>/^[0-9A-F]{48}$/.test(e.data)?resolve(e.data):reject(failed())
      socket.onerror=socket.onclose=()=>reject(failed())
    })
    const offer=async()=>{
      await pc.setLocalDescription(await pc.createOffer())
      if(pc.iceGatheringState!=='complete')await new Promise(resolve=>{
        const timer=setTimeout(done,3500)
        function done(){pc.onicegatheringstatechange=null;clearTimeout(timer);resolve()}
        pc.onicegatheringstatechange=()=>{if(pc.iceGatheringState==='complete')done()}
      })
    }
    const [epoch]=await Promise.all([session,offer()])
    if(finished||socket.readyState!==1)throw failed()
    transfer=createTransfer(new Uint8Array(await sign(epoch)))
    // Only this one encrypted SDP exchange uses the service.
    const signal=async(path,{body})=>new Promise((resolve,reject)=>{
      if(path!=='/signal'||body.size>49152)return reject(failed())
      socket.onmessage=e=>e.data instanceof ArrayBuffer?resolve(new Response(e.data)):reject(failed())
      socket.onerror=socket.onclose=()=>reject(failed())
      socket.send(body)
    })
    const answer=await transfer.post('/signal',{sdp:pc.localDescription.sdp},undefined,signal)
    socket.close()
    if(finished||!answer.sdp||expected&&expected!==answer.code)throw failed()
    await pc.setRemoteDescription({type:'answer',sdp:answer.sdp})
    if(dc.readyState!=='open')await new Promise((resolve,reject)=>{
      dc.onopen=resolve
      dc.onclose=dc.onerror=()=>reject(failed())
    })
    const send=peerTransport(dc,Math.min(16384,pc.sctp?.maxMessageSize||16384))
    transfer.select(send,undefined,send)
    const hello=await transfer.post('/hello',{quiet:true})
    if(hello.code!==answer.code||finished)throw failed()
    dc.addEventListener('close',()=>{if(!finished)disconnected()})
    return {transfer,hello,id:room.slice(0,32),epoch,send,dispose,
      alive:()=>dc.readyState==='open'&&!['failed','disconnected','closed'].includes(pc.connectionState)}
  }
  try{
    return await Promise.race([negotiate(),new Promise((_,reject)=>{alarm=setTimeout(()=>reject(failed()),24000)})])
  }catch{dispose();throw failed()}
  finally{clearTimeout(alarm)}
}

// A new connection within the same receiver session can use the authenticated
// receipt to resume. Never replay an offer or move a transfer to another boot.
async function pairedRoute(raw,expected,disconnected){
  const first=await pairDirect(raw,expected,disconnected)
  const {transfer,hello,id,epoch}=first
  let active=first,reconnecting,disposed=false
  async function replace(){
    if(disposed)throw Error('配对页面已关闭')
    if(!reconnecting)reconnecting=pairDirect(raw,hello.code,disconnected).then(next=>{
      if(disposed||next.epoch!==epoch||next.id!==id){
        next.dispose()
        throw Error('电脑已重启，请重新选择文件')
      }
      active.dispose()
      active=next
    }).finally(()=>{reconnecting=null})
    return reconnecting
  }
  const send=(path,options)=>active.send(path,options)
  let stalled=false
  const recover=async(path,options)=>{
    if(stalled||!active.alive()){
      await replace()
      stalled=false
    }
    if(options.signal.aborted)throw new DOMException('Cancelled','AbortError')
    try{return await send(path,options)}
    catch(e){
      // SCTP may remain 'open' while ordered bytes and receipts stop arriving.
      if(options.signal.aborted || !active.alive())stalled=true
      throw e
    }
  }
  transfer.select(send,undefined,recover)
  return {transfer,hello,id,routes:{
    connect:()=>hello,dispose(){disposed=true;active.dispose()},start(){},finish(){},
    alive:()=>active.alive(),
    async offer(files,thumb,signal){
      if(!active.alive())await replace()
      return transfer.post('/offer',{files,thumb,stream:'parallel',recover:true},signal)
    }
  }}
}
