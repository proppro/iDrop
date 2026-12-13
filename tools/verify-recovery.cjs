const {chromium}=require('playwright-core')
const {readFile,readdir}=require('node:fs/promises')
const {join}=require('node:path')
const {randomBytes}=require('node:crypto')
const assert=require('node:assert/strict')
async function run(){
 const qa=process.argv[2]
 const link=(await readFile(join(qa,'remote-test-link'),'utf8')).trim()
 assert(link.startsWith('http://127.0.0.1:49186/send#'))
 const browser=await chromium.launch({channel:'msedge'})
 try{
  for(const mode of ['lost-ack','lost-tail','lost-middle','empty-tail']){
   const page=await browser.newPage()
   await page.addInitScript(mode=>{
    Object.defineProperty(window,'RTCPeerConnection',{value:undefined})
    const raw=window.fetch,nativeSend=WebSocket.prototype.send
    const clients=new Map(),mark=mode==='lost-middle'?31:65
    window.infoTest={n:0,lanes:0,offers:0,receipts:0,resends:0,intercepted:false}
    const m=window.infoTest
    window.fetch=(path,options)=>{
     if(path==='/offer')m.offers++
     if(path==='/receipt')m.receipts++
     if(path==='/chunk')m.resends++
     return raw.call(window,path,options)
    }
    WebSocket.prototype.send=function(v){
     if(!clients.has(this)){
       clients.set(this,[])
       const orig=this.onmessage
       this.onmessage=function(e){
         const idx=clients.get(this).shift()
         if(idx===mark&&mode==='lost-ack'){m.intercepted=true;return}
         orig.call(this,e)
       }
       clients.get(this).push(-1)
       return nativeSend.call(this,v)
     }
     const idx=m.n++
     if(idx===mark && mode!=='lost-ack'){m.intercepted=true;return}
     clients.get(this).push(idx)
     m.lanes=clients.size
     nativeSend.call(this,v)
    }
   },mode)
   await page.goto(link)
   await page.waitForFunction(()=>document.querySelector('#connection').textContent.includes('流式'))
   const name='check-'+Date.now()+'-'+mode
   const file={name:name+'.jpg',mimeType:'application/octet-stream',buffer:randomBytes(65*65536+(mode==='empty-tail'?0:2476))}
   const files=[file]
   if(mode==='empty-tail')files.push({name:name+'.txt',mimeType:'text/plain',buffer:Buffer.alloc(0)})
   const t=Date.now()
   await page.locator('#picker').setInputFiles(files)
   await page.locator('#files').waitFor({timeout:35000})
   const m=await page.evaluate(()=>window.infoTest)
   console.log(mode,m,await page.locator('#status').textContent(),Date.now()-t)
   assert.equal(m.offers,1)
   assert(m.intercepted&&m.receipts>0)
   assert.equal(m.resends,mode==='lost-ack'?0:1)
   assert.equal(await page.locator('#status').textContent(),files.length===1?'已送达':'已送达 2 个文件')
   for(const f of files)assert(f.buffer.equals(await readFile(join(qa,'Received',f.name))))
   const saved=await readdir(join(qa,'Received'))
   assert.equal(saved.filter(n=>n.startsWith(name)).length,files.length)
   assert(!saved.some(n=>n.endsWith('.partial')))
   await page.close()
  }
 }finally{await browser.close()}
}
run().catch(e=>{console.error(e.name,e.stack.split('\n').find(l=>l.includes('verify-recovery.cjs')));process.exitCode=1})
