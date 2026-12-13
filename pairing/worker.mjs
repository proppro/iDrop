// Only the static phone UI and one encrypted offer/answer per connection.
// No account database, object storage, upload handler, or general proxy.
const error=status=>new Response(null,{status})
const hex=buf=>Array.from(new Uint8Array(buf),b=>b.toString(16).padStart(2,'0')).join('')
export default {
 async fetch(request,env){
  const url=new URL(request.url)
  if(request.method!=='GET'||url.search)return error(404)
  if(url.pathname==='/pair'){
   return new Response(PHONE_HTML,{headers:{
    'Content-Type':'text/html; charset=utf-8','Cache-Control':'no-store',
    'Referrer-Policy':'no-referrer','X-Content-Type-Options':'nosniff',
    'Content-Security-Policy':"default-src 'none'; script-src 'unsafe-inline'; worker-src blob:; style-src 'unsafe-inline'; connect-src 'self' "+(url.protocol==='https:'?'wss://':'ws://')+url.host+"; img-src blob: data:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'"
   }})
  }
  const match=/^\/(host|join)\/([a-f0-9]{64})$/.exec(url.pathname)
  if(!match||request.headers.get('Upgrade')?.toLowerCase()!=='websocket')return error(404)
  const [,role,room]=match
  if(role==='host'){
   const token=request.headers.get('Authorization')?.match(/^Bearer ([a-f0-9]{64})$/)?.[1]
   if(!token||hex(await crypto.subtle.digest('SHA-256',new TextEncoder().encode(token)))!==room||
     !/^[A-F0-9]{48}$/.test(request.headers.get('X-Epoch')))return error(403)
  }else if(request.headers.get('Origin')!==url.origin)return error(403)
  const id=env.ROOMS.idFromName(room)
  const headers=new Headers({Upgrade:'websocket'})
  if(role==='host')headers.set('X-Epoch',request.headers.get('X-Epoch'))
  return env.ROOMS.get(id).fetch('https://room/'+role,{headers})
 }
}
export class Room {
 constructor(ctx){
  this.ctx=ctx
  ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair('ping','pong'))
 }
 fetch(r){
  const host=new URL(r.url).pathname==='/host'
  const old=this.ctx.getWebSockets('host').find(ws=>ws.readyState===1)
  if(!host && (!old||old.readyState!==1))return error(503)
  const now=Date.now()
  for(const s of this.ctx.getWebSockets('guest')){
   if(now-s.deserializeAttachment().at>30000)s.close(1000)
  }
  if(!host && this.ctx.getWebSockets('guest').length>=8)return error(429)
  const [client,socket]=Object.values(new WebSocketPair())
  if(host){
   old?.close(1000)
   this.ctx.acceptWebSocket(socket,['host'])
   socket.serializeAttachment({epoch:r.headers.get('X-Epoch')})
  }else{
   const key=crypto.getRandomValues(new Uint8Array(16))
   this.ctx.acceptWebSocket(socket,['guest',hex(key)])
   socket.serializeAttachment({at:now,key,sent:false})
   socket.send(old.deserializeAttachment().epoch)
  }
  return new Response(null,{status:101,webSocket:client})
 }
 webSocketMessage(socket,data){
  const meta=socket.deserializeAttachment()
  if(!(data instanceof ArrayBuffer)||data.byteLength<28||data.byteLength>49152)return socket.close(1008)
  if(meta.epoch){
   const [guest]=this.ctx.getWebSockets(hex(data.slice(0,16)))
   if(!guest||guest.readyState!==1||!guest.deserializeAttachment().sent)return
   guest.send(data.slice(16))
   guest.close(1000)
   return
  }
  const host=this.ctx.getWebSockets('host').find(ws=>ws.readyState===1)
  if(meta.sent||!host||host.readyState!==1||Date.now()-meta.at>30000)return socket.close(1008)
  socket.serializeAttachment({...meta,sent:true})
  const frame=new Uint8Array(16+data.byteLength)
  frame.set(meta.key)
  frame.set(new Uint8Array(data),16)
  host.send(frame.buffer)
 }
 webSocketClose(ws,code){if(ws.readyState===2)ws.close(1000)}
 webSocketError(ws){ws.close(1011)}
}
