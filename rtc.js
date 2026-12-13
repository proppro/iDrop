// HTTPS gateway, separate pairing from LAN. Keep the saved key across app
// restarts, but derive a different in-memory traffic key at every boot.
async function remoteTrafficKey(secret){
  const stop=new AbortController(), timer=setTimeout(()=>stop.abort(),15000)
  try{
    const response=await fetch('/epoch',{signal:stop.signal,cache:'no-store',credentials:'omit',redirect:'error'})
    const epoch=await response.text()
    if(!response.ok||!/^[A-F0-9]{48}$/.test(epoch)||!crypto.subtle)throw Error()
    const key=await crypto.subtle.importKey('raw',secret,{name:'HMAC',hash:'SHA-256'},false,['sign'])
    return new Uint8Array(await crypto.subtle.sign('HMAC',key,new TextEncoder().encode(epoch)))
  }catch{throw Error('跨网入口不可用，请确认电脑在线')}
  finally{clearTimeout(timer)}
}
function peerTransport(dc,frameSize=16384){
  let next=1,queue=Promise.resolve()
  const waiting=new Map()
  dc.binaryType='arraybuffer'
  dc.bufferedAmountLowThreshold=262144
  const failure=()=>Error('直连中断，请重新发送')
  function stop(){
    for(const item of waiting.values())item.fail(failure())
    dc.close()
  }
  dc.onerror=dc.onclose=stop
  dc.onmessage=({data})=>{
    if(!(data instanceof ArrayBuffer)||data.byteLength<6)return stop()
    const header=new DataView(data), item=waiting.get(header.getUint32(0))
    if(!item)return
    try{item.ok(new Response(data.slice(6),{status:header.getUint16(4)}))}
    catch{stop()}
  }
  function drain(){
    if(dc.bufferedAmount<1048576)return
    return new Promise((resolve,reject)=>{
      const timer=setTimeout(()=>finish(false),15000)
      const low=()=>finish(true), closed=()=>finish(false)
      // Some mobile browsers miss the low-water event during backgrounding.
      const poll=setInterval(()=>{if(dc.bufferedAmount<=dc.bufferedAmountLowThreshold)low()},100)
      function finish(ok){
        clearInterval(poll)
        clearTimeout(timer)
        dc.removeEventListener('bufferedamountlow',low)
        dc.removeEventListener('close',closed)
        if(ok)resolve()
        else reject(failure())
      }
      dc.addEventListener('bufferedamountlow',low)
      dc.addEventListener('close',closed)
      if(dc.bufferedAmount<=dc.bufferedAmountLowThreshold)low()
    })
  }
  return function request(path,{body,headers,signal}){
    if(dc.readyState!=='open'||signal?.aborted)return Promise.reject(failure())
    const id=next++
    return new Promise((resolve,reject)=>{
      const abort=()=>finish(reject,new DOMException('Cancelled','AbortError'))
      const timer=setTimeout(()=>finish(reject,failure()),75000)
      function finish(fn,value){
        if(!waiting.delete(id))return
        clearTimeout(timer)
        signal?.removeEventListener('abort',abort)
        fn(value)
      }
      waiting.set(id,{ok:v=>finish(resolve,v),fail:e=>finish(reject,e)})
      signal?.addEventListener('abort',abort,{once:true})
      // Serialize the frames, not the acknowledgements. The receiver bounds file
      // blocks in flight. Finish a started frame before sending another one.
      queue=queue.then(async()=>{
        const bytes=new Uint8Array(await body.arrayBuffer())
        if(!waiting.has(id))return
        dc.send(JSON.stringify({id,path,size:bytes.length,session:headers?.['X-Transfer'],index:Number(headers?.['X-Index'])}))
        for(let i=0;i<bytes.length;i+=frameSize){
          if(dc.bufferedAmount>=1048576)await drain()
          dc.send(bytes.buffer.slice(i,i+frameSize))
        }
      }).catch(stop)
    })
  }
}
// One ordered, encrypted stream avoids a new HTTP request per block.
// Approval always uses a separate request and must finish before data starts.
function streamTransport(socket){
  const pending=[]
  socket.binaryType='arraybuffer'
  function stop(){
    socket.close()
    for(const entry of pending.splice(0))entry.fail()
  }
  socket.onclose=socket.onerror=stop
  socket.onmessage=({data})=>{
    if(!pending.length || !(data instanceof ArrayBuffer) || data.byteLength<28)return stop()
    pending.shift().ok(data)
  }
  return function stream(path,{body,headers,signal}){
    return new Promise((resolve,reject)=>{
      if(socket.readyState!==1 || signal?.aborted || pending.length>=32)
        return reject(Error('中转已断开，请重新发送'))
      let packet=body
      if(path==='/chunk'){
        const header=new Uint8Array(20)
        header.set(Uint8Array.from(headers['X-Transfer'].match(/../g),s=>parseInt(s,16)))
        new DataView(header.buffer).setUint32(16,Number(headers['X-Index']))
        packet=new Blob([header,body])
      }else if(path!=='/probe')throw Error('无效请求')
      const timer=setTimeout(stop,65000)
      function finish(bytes){
        clearTimeout(timer)
        signal?.removeEventListener('abort',stop)
        if(bytes)resolve(new Response(bytes))
        else reject(Error('中转已断开，请重新发送'))
      }
      pending.push({ok:finish,fail:()=>finish(null)})
      signal?.addEventListener('abort',stop,{once:true})
      try{socket.send(packet)}catch{stop()}
    })
  }
}
function createRemoteRoutes(transfer,expectedCode,show){
  let info,pc,channel,transport,opening,disposed=false
  const online=()=>channel?.readyState==='open' && !['failed','closed','disconnected'].includes(pc?.connectionState)
  async function timed(path,data,origin,limit,signal){
    const controller=new AbortController(),abort=()=>controller.abort()
    const timer=setTimeout(abort,limit)
    if(signal?.aborted)abort()
    signal?.addEventListener('abort',abort,{once:true})
    try{
      const r=await transfer.post(path,data,controller.signal,origin)
      if(!/^[A-F0-9]{6}$/.test(r.code)||expectedCode&&r.code!==expectedCode||info&&r.code!==info.code)
        throw Error('配对信息已变化，请重新扫码')
      return r
    }finally{clearTimeout(timer);signal?.removeEventListener('abort',abort)}
  }
  async function open(){
    if(disposed||typeof RTCPeerConnection==='undefined')return
    let candidate
    try{
      pc?.close()
      const stun=info.stun==='stun:stun.cloudflare.com:3478'?info.stun:null
      pc=candidate=new RTCPeerConnection({iceServers:stun?[{urls:stun}]:[]})
      channel=pc.createDataChannel('idrop-v1',{ordered:true})
      transport=peerTransport(channel)
      await pc.setLocalDescription(await pc.createOffer())
      if(pc.iceGatheringState!=='complete')await new Promise(resolve=>{
        const timer=setTimeout(resolve,4500)
        pc.onicegatheringstatechange=()=>{if(pc.iceGatheringState==='complete'){clearTimeout(timer);resolve()}}
      })
      if(disposed)throw Error()
      const answer=await timed('/signal',{sdp:pc.localDescription.sdp},'',16000)
      if(!answer.sdp||disposed)throw Error()
      await pc.setRemoteDescription({type:'answer',sdp:answer.sdp})
      if(!online())await new Promise((resolve,reject)=>{
        const timer=setTimeout(reject,12500)
        channel.onopen=()=>{clearTimeout(timer);resolve()}
      })
    }catch{candidate?.close()}
  }
  // Take only ready, authenticated paths. A slow or disconnected path
  // must not block the offer or force a new pairing.
  const lanes=new Set()
  let compare=false, preferSingle=false, slowRelay=false
  let peerMs=Infinity,peerOK=false,usePeer=false,uploading=false,openingLanes=0
  const ready=()=>[...lanes].filter(l=>l.ws.readyState===1)
  const direct=()=>peerOK && online() && (slowRelay || peerMs<=Math.min(...ready().map(l=>l.rtt))*1.20+10)
  function label(){
    if(disposed)return
    show(usePeer?'点对点直连':ready().length?'加密中转 · 流式':'加密中转')
  }
  async function measure(origin){
    const start=performance.now(),size=4096
    const response=await timed('/probe',{pad:'0'.repeat(size)},origin,5500)
    if(response.bytes!==size+10)throw Error()
    return performance.now()-start
  }
  async function openStream(){
    if(disposed||typeof WebSocket==='undefined')return
    openingLanes++
    let ws
    try{
      ws=new WebSocket((location.protocol==='https:'?'wss://':'ws://')+location.host+'/stream')
      await new Promise((resolve,reject)=>{
        const timer=setTimeout(reject,6500)
        ws.onopen=()=>{clearTimeout(timer);resolve()}
        ws.onerror=()=>{clearTimeout(timer);reject()}
      })
      if(disposed)throw Error()
      const send=streamTransport(ws)
      const lane={ws,send,rtt:await measure(send),busy:0,latency:0}
      if(disposed||ws.readyState!==1)throw Error()
      lanes.add(lane)
      ws.addEventListener('close',()=>{lanes.delete(lane);label()},{once:true})
      if(!uploading){usePeer=direct();label()}
    }catch{ws?.close()}
    finally{openingLanes--}
  }
  function prepare(count=1){
    const missing=count-ready().length-openingLanes
    for(let n=0;n<missing;n++)openStream()
    if(!online()&&!opening){
      peerOK=false
      opening=open().then(async()=>{
        if(!online()||disposed)return
        peerMs=await measure(transport)
        peerOK=true
        if(!uploading){usePeer=direct();label()}
      }).catch(()=>pc?.close()).finally(()=>{opening=null})
    }
  }
  async function connect(){
    info=await timed('/hello',{quiet:true},'',10000)
    label()
    prepare()
    return info
  }
  function offer(files,thumb,signal){
    const total=files.reduce((sum,f)=>sum+f.size,0)
    usePeer=direct()
    compare=!usePeer && !preferSingle && total>=3145728
    prepare(compare?3:1)
    label()
    const stream=usePeer||ready().length?'parallel':'http'
    return transfer.post('/offer',{files,thumb,stream,recover:true},signal,usePeer?transport:'')
  }
  function start(){
    uploading=true
    usePeer=direct()
    label()
    // Compare real, in-order delivery on one and several streams. Use
    // ordinary file bytes and exclude startup and the switch between paths.
    let primary, parallel=false, sampleAt, sampleBytes, singleRate
    function delivered(index,done){
      if(usePeer || !primary || !compare)return
      const now=performance.now()
      if(index===3 || index===23){sampleAt=now;sampleBytes=done}
      if(index===7)parallel=ready().length>1
      if(index===15 || index===39){
        const rate=(done-sampleBytes)/Math.max(1,now-sampleAt)
        if(!rate)return
        slowRelay=rate<512
        if(index===15)singleRate=rate
        else if(parallel && singleRate && rate<singleRate*1.1){
          preferSingle=true
          parallel=false
        }
      }
    }
    transfer.select((path,options)=>{
      if(path==='/cancel')return fetch(path,options)
      if(!usePeer && direct()){usePeer=true;label()}
      if(usePeer && online())return transport(path,options)
      if(usePeer){usePeer=false;label()}
      const available=ready()
      if(!available.length)return fetch(path,options)
      const cost=l=>(l.busy+1)*Math.max(10,l.latency||l.rtt)
      if(!available.includes(primary))primary=available.reduce((a,b)=>a.rtt<=b.rtt?a:b)
      const lane=parallel?available.reduce((a,b)=>cost(a)<=cost(b)?a:b):primary
      lane.busy++
      const start=performance.now()
      return lane.send(path,options).then(response=>{
        const delay=performance.now()-start
        lane.latency=lane.latency?lane.latency*.8+delay*.2:delay
        return response
      }).finally(()=>lane.busy--)
    },delivered)
  }
  function finish(){
    uploading=false
    transfer.select('')
    usePeer=direct()
    label()
  }
  return {connect,offer,start,finish,dispose(){
    disposed=true
    for(const lane of lanes)lane.ws.close()
    pc?.close()
  }}
}
