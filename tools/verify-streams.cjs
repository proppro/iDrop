// Feed the real route chooser an identical baseline, then simulate shared
// and independent stream capacity. No external network or pairing data.
const {readFileSync}=require('node:fs')
const {join}=require('node:path')
const {runInNewContext}=require('node:vm')
const assert=require('node:assert/strict')
async function check(faster){
 let now=0, send, delivered, sockets=0
 const lanes=[], acks=[]
 class WebSocket {
  readyState=1
  id=++sockets
  constructor(){queueMicrotask(()=>this.onopen())}
  addEventListener(){}
  close(){this.readyState=3}
  send(){
   lanes.push(this.id)
   acks.push(()=>this.onmessage({data:new ArrayBuffer(36)}))
  }
 }
 const ctx={WebSocket,location:{protocol:'https:',host:'test.invalid'},performance:{now:()=>now},
  AbortController,setTimeout,clearTimeout,Blob,Response,ArrayBuffer}
 const create=runInNewContext(readFileSync(join(__dirname,'../rtc.js'),'utf8')+'\ncreateRemoteRoutes',ctx)
 const routes=create({
  post:async path=>({code:'ABC123',bytes:4106}),
  select:(a,b)=>{send=a;delivered=b}
 },'ABC123',()=>{})
 await routes.connect()
 await new Promise(setImmediate)
 await routes.offer([{size:8*1024*1024}])
 await new Promise(setImmediate)
 routes.start()
 const pending=[]
 for(let i=0;i<128;i++){
  pending.push(send('/chunk',{headers:{'X-Transfer':'AA'.repeat(16),'X-Index':String(i)},body:new Blob()}))
  if(pending.length===8){
   acks.shift()()
   await pending.shift()
   now+=(i>=23&&faster)?75:250
   delivered(i-7,(i-6)*65536)
  }
 }
 for(const ack of acks)ack()
 await Promise.all(pending)
 routes.finish()
 routes.dispose()
 assert.equal(new Set(lanes.slice(0,15)).size,1)
 assert.equal(new Set(lanes.slice(16,40)).size,3)
 assert.equal(new Set(lanes.slice(60)).size,faster?3:1)
 console.log('PASS',faster?'keep faster parallel streams':'return to single stream on shared link')
}
check(false).then(()=>check(true)).catch(e=>{console.error(e);process.exitCode=1})
