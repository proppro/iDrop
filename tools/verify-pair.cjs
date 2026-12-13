// Run exclusively with an isolated --qa build and a local Worker emulator.
const {chromium}=require('playwright-core')
const {readFile}=require('node:fs/promises')
const {join,resolve}=require('node:path')
const {spawn}=require('node:child_process')
const {randomBytes,createHash}=require('node:crypto')
const assert=require('node:assert/strict')
const local=require('../pairing/local.cjs')
const sleep=ms=>new Promise(done=>setTimeout(done,ms))
const home='http://127.0.0.1:49187'
const dir=resolve(process.argv[2]),qa=join(dir,'qa')
const hash=b=>createHash('sha256').update(b).digest('hex')
let app,peer,server,browser
async function launch(second=false){
 const instance=spawn(join(dir,'iDrop.exe'),['--qa','--auto','--tray','--pair-local',...(second?['--peer']:[])],{windowsHide:true,stdio:'ignore'})
 if(second)peer=instance
 else app=instance
 for(let i=0;i<80;i++){
  if(instance.exitCode!==null)throw Error('QA launch failed')
  await sleep(200)
  try{
   const r=await fetch('http://127.0.0.1:'+(second?49188:49186)+'/epoch')
   if(!r.ok)continue
   const link=(await readFile(join(second?join(dir,'qa-peer'):qa,'remote-test-link'),'utf8')).trim()
   if(!link.startsWith(home+'/pair#'))continue
   await sleep(550)
   return {link,epoch:await r.text()}
  }catch{}
 }
 throw Error('QA service did not start')
}
async function stop(appInstance=app){
 const app=appInstance
 if(app?.exitCode===null){
   const closed=new Promise(r=>app.once('exit',r))
   app.kill()
   await closed
 }
}
async function run(){
 server=await local()
 for(const path of ['/offer','/signal','/chunk','/stream','/host','/status']){
  assert.equal((await fetch(home+path,{method:'POST',body:'test'})).status,404)
 }
 const first=await launch()
 browser=await chromium.launch({channel:'msedge'})
 let ctx=await browser.newContext()
 let posts=0
 async function instrument(ctx){
 await ctx.addInitScript(()=>{
   window.signalSizes=[]
   window.offers=0
   const decode=HTMLImageElement.prototype.decode
   HTMLImageElement.prototype.decode=async function(){
    if(window.slowImage)await new Promise(r=>setTimeout(r,3200))
    return decode.call(this)
   }
   window.maxFrame=0
   const dead=new WeakSet()
   const create=RTCPeerConnection.prototype.createDataChannel
   RTCPeerConnection.prototype.createDataChannel=function(...args){
     const ch=create.apply(this,args)
     ch.addEventListener('message',event=>{
       if(window.loseLast && event.data instanceof ArrayBuffer && new DataView(event.data).getUint32(0)===window.finalId){
         event.stopImmediatePropagation()
         window.loseLast=false
         ch.close()
       }
     })
     return ch
   }
   const emit=RTCDataChannel.prototype.send
   RTCDataChannel.prototype.send=function(frame){
     if(dead.has(this))return
     if(typeof frame!=='string')maxFrame=Math.max(maxFrame,frame.byteLength)
     if(typeof frame==='string'){
       const req=JSON.parse(frame)
       if(req.path==='/offer'){offers++;window.offerDelay=performance.now()-window.picked}
       if(window.silent && req.path==='/chunk' && req.index===0){
         window.silent=false
         dead.add(this)
         return
       }
       if(window.loseLast && req.path==='/chunk' && req.index===6)window.finalId=req.id
       if(window.interrupt && req.path==='/chunk' && req.index===6){
         window.interrupt=false
         this.close()
         return
       }
     }
     return emit.call(this,frame)
   }
   const raw=WebSocket.prototype.send
   WebSocket.prototype.send=function(data){
    signalSizes.push(data.size||data.byteLength||data.length)
    return raw.call(this,data)
   }
 })
 ctx.on('request',req=>{if(req.method()==='POST')posts++})
 }
 await instrument(ctx)
 async function open(url){
  const page=await ctx.newPage()
  page.on('websocket',ws=>{
   console.log('WS',new URL(ws.url()).pathname.split('/')[1])

   ws.on('socketerror',()=>console.log('WS handshake failed'))
  })
  page.on('pageerror',err=>console.log('Page error',err.name))
  page.on('console',m=>{if(m.type()==='error')console.log('Browser error',m.text().match(/(403|404|429|500|503|ERR_[A-Z_]+)/)?.[0]||'script')})
  await page.goto(url)
  try{await page.locator('#connection.on').waitFor({timeout:27000})}
  catch(e){console.log('Failed to connect:',await page.locator('#status').textContent());throw e}
  assert.equal(await page.locator('#connection').textContent(),'点对点直连')
  assert.ok(/^#d=[a-f0-9]{32}$/.test(new URL(page.url()).hash))
  return page
 }
 async function transfer(page,size,folder=qa){
  const files=[0,size,3296].map((n,i)=>({name:'pair-'+Date.now()+'-'+i+'.bin',mimeType:'application/octet-stream',buffer:randomBytes(n)}))
  const start=Date.now()
  await page.locator('#picker').setInputFiles(files)
  await page.locator('#files').waitFor({timeout:180000})
  const status=await page.locator('#status').textContent()
  console.log('Direct bytes',size,'ms',Date.now()-start,status)
  assert.equal(status,'已送达 3 个文件')
  for(const f of files)assert.equal(hash(f.buffer),hash(await readFile(join(folder,'Received',f.name))))
 }
 let page=await open(first.link)
 const bookmark=page.url()
 const offered=await page.evaluate(()=>signalSizes)
 console.log('SDP',offered)
 assert(offered.length>=1&&offered.every(n=>n>28&&n<49000))
 await server.dispose();server=null
 await transfer(page,Number(process.env.IDROP_PAIR_MIB||8)*1048576+1721)
 if(process.env.IDROP_PERF){
  const size=Number(process.env.IDROP_PERF)
  const name='browser-'+Date.now()+'.bin'
  const result=await page.evaluate(async({size,name})=>{
   const bytes=Array.from({length:size},(_,i)=>new Uint8Array(1048576).fill(i))
   const f=new File(bytes,name)
   const start=performance.now()
   await send([f])
   return [Math.round(performance.now()-start),document.querySelector('#status').textContent]
  },{size,name})
  const expected=createHash('sha256')
  for(let i=0;i<size;i++)expected.update(Buffer.alloc(1048576,i))
  assert.equal(hash(await readFile(join(qa,'Received',name))),expected.digest('hex'))
  console.log('Direct in-page MiB',size,'ms',result[0],result[1])
 }
 assert.equal(posts,0);assert.deepEqual(await page.evaluate(()=>signalSizes),offered)
 console.log('PASS signal service offline during direct file transfer, no HTTP uploads, exact SHA-256')
 await page.close()
 const storageState=await ctx.storageState()
 await browser.close()
 browser=await chromium.launch({channel:'msedge'})
 ctx=await browser.newContext({storageState})
 await instrument(ctx)
 server=await local()
 page=await open(bookmark)
 await page.close()
 console.log('PASS desktop automatically reconnects after service outage')
 await stop()
 const next=await launch()
 assert(first.epoch!==next.epoch && first.link===next.link)
 page=await open(bookmark)
 await transfer(page,312403)
 assert.equal(posts,0)
 console.log('PASS browser bookmark, fresh session after both restarts, SDP bytes',await page.evaluate(()=>signalSizes))
 const imageName='slow-'+Date.now()+'.jpeg'
 const latency=await page.evaluate(async name=>{
   window.slowImage=true
   window.picked=performance.now()
   await send([new File([new Uint8Array(4299162).fill(37)],name,{type:'image/jpeg'})])
   return {ms:Math.round(offerDelay),maxFrame,status:document.getElementById('status').textContent}
 },imageName)
 console.log('Simulated slow photo preview',latency)
 assert(latency.ms<1000&&latency.maxFrame<=16384&&latency.status==='已送达')
 assert.equal(hash(await readFile(join(qa,'Received',imageName))),hash(Buffer.alloc(4299162,37)))
 await page.evaluate(()=>{window.silent=true;window.offers=0})
 await transfer(page,4299162)
 assert.deepEqual(await page.evaluate(()=>[silent,offers]),[false,1])
 console.log('PASS silent stall at first block, no extra prompt')
 await page.evaluate(()=>{window.interrupt=true;window.offers=0})
 await transfer(page,5*1048576+13)
 assert.deepEqual(await page.evaluate(()=>[interrupt,offers]),[false,1])
 assert.equal(posts,0)
 console.log('PASS lost data channel, same transfer, no second prompt')
 await page.evaluate(()=>{window.loseLast=true;window.offers=0})
 await transfer(page,262145)
 assert.deepEqual(await page.evaluate(()=>[loseLast,offers]),[false,1])
 assert.equal(posts,0)
 console.log('PASS lost last acknowledgement and closed channel, save confirmed on new channel')
 await page.close()
 const other=await launch(true)
 page=await open(other.link)
 assert.notEqual(page.url(),bookmark)
 await transfer(page,102473,join(dir,'qa-peer'))
 await page.locator('#switcher').click()
 await page.locator('#devices button:not([disabled])').first().click()
 await page.waitForURL(bookmark)
 await page.locator('#connection.on').waitFor()
 await transfer(page,512345)
 console.log('PASS second computer, correct destination after switching without a QR')
 page.on('dialog',dialog=>dialog.accept())
 await page.locator('#switcher').click()
 await page.locator('#forget').click()
 await page.waitForFunction(()=>document.getElementById('pc').textContent==='扫码配对')
 assert.equal(await page.evaluate(()=>JSON.parse(localStorage.getItem('idrop.paired')).length),1)
 console.log('PASS forget removes only selected computer')
 await page.close()
}
run().catch(e=>{console.error(e.name,e.stack?.split('\n').filter(l=>l.includes('verify-pair')).slice(0,2));process.exitCode=1})
 .finally(async()=>{await browser?.close();if(peer)await stop(peer);await stop();await server?.dispose()})
