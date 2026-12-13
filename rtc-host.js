// Hidden WebView2 receiver. Only authenticated signaling reaches this document.
// Binary frames from a peer can target only encrypted file operations.
const peers = new Set()
const allowed = new Set(['/hello','/probe','/offer','/chunk','/cancel','/receipt'])
function gather(pc){
  return new Promise(resolve=>{
    if(pc.iceGatheringState==='complete')return resolve()
    const timer=setTimeout(finish,4500)
    function finish(){
      clearTimeout(timer)
      pc.onicegatheringstatechange=null
      resolve()
    }
    pc.onicegatheringstatechange=()=>{if(pc.iceGatheringState==='complete')finish()}
  })
}
function accept(pc){
  let active=false, timer, stopped=false
  const requests=new Map()
  function close(){
    if(stopped)return
    stopped=true
    clearTimeout(timer)
    for(const controller of requests.values())controller.abort()
    requests.clear()
    peers.delete(pc)
    pc.close()
  }
  function touch(){
    clearTimeout(timer)
    timer=setTimeout(close,active?180000:22000)
  }
  peers.add(pc)
  touch()
  pc.onconnectionstatechange=()=>{if(['failed','closed'].includes(pc.connectionState))close()}
  pc.ondatachannel=({channel:ch})=>{
    if(active || ch.label!=='idrop-v1')return close()
    active=true
    touch()
    ch.binaryType='arraybuffer'
    ch.onclose=ch.onerror=close
    let frame=null
    async function forward(f){
      const controller=new AbortController()
      requests.set(f.id,controller)
      try{
        const headers={}
        if(f.path==='/chunk'){
          headers['X-Transfer']=f.session
          headers['X-Index']=String(f.index)
        }
        const response=await fetch(f.path,{method:'POST',headers,body:f.bytes,signal:controller.signal,redirect:'error',credentials:'omit'})
        const reply=new Uint8Array(await response.arrayBuffer())
        if(reply.length>8192)throw Error()
        const message=new Uint8Array(6+reply.length),view=new DataView(message.buffer)
        view.setUint32(0,f.id)
        view.setUint16(4,response.status)
        message.set(reply,6)
        if(ch.readyState==='open')ch.send(message)
      }catch{close()}
      finally{requests.delete(f.id)}
    }
    ch.onmessage=({data})=>{
      touch()
      try{
        if(typeof data==='string'){
          if(frame || data.length>300)throw Error()
          const {id,path,size,session,index}=JSON.parse(data)
          if(!Number.isSafeInteger(id)||id<1||id>0xffffffff || !allowed.has(path) ||
              requests.has(id)||requests.size>=36 || !Number.isInteger(size)||size<28||size>2097180)throw Error()
          if(path==='/chunk' && (!/^[A-F0-9]{32}$/.test(session)||!Number.isSafeInteger(index)||index<0))throw Error()
          frame={id,path,session,index,size,bytes:null,used:0}
        }else{
          if(!frame||!data.byteLength||data.byteLength>65536)throw Error()
          if(frame.used+data.byteLength>frame.size)throw Error()
          if(!frame.used && data.byteLength===frame.size)frame.bytes=new Uint8Array(data)
          else{
            frame.bytes??=new Uint8Array(frame.size)
            frame.bytes.set(new Uint8Array(data),frame.used)
          }
          frame.used+=data.byteLength
          if(frame.used===frame.size){forward(frame);frame=null}
        }
      }catch{close()}
    }
  }
  return close
}
chrome.webview.addEventListener('message',async({data:{id,sdp,stun}})=>{
  let close
  try{
    if(peers.size>=4)throw Error()
    const pc=new RTCPeerConnection({iceServers:stun?[{urls:stun}]:[]})
    close=accept(pc)
    await pc.setRemoteDescription({type:'offer',sdp})
    await pc.setLocalDescription(await pc.createAnswer())
    await gather(pc)
    chrome.webview.postMessage({id,sdp:pc.localDescription.sdp})
  }catch{
    close?.()
    chrome.webview.postMessage({id,sdp:''})
  }
})
chrome.webview.postMessage({ready:true})
